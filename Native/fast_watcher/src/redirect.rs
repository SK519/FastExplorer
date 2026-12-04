use crate::config::is_default_explorer_enabled;
use crate::process::{
    extract_args_from_command_line, get_process_command_line, launch_or_activate_fast_explorer,
    to_wide_null,
};
use std::time::Duration;
use windows::core::{GUID, Interface, PCWSTR, PWSTR, VARIANT, w};
use windows::Win32::Foundation::{COLORREF, HANDLE, HWND, LPARAM, RECT, WPARAM};
use windows::Win32::System::Com::{
    CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, IServiceProvider, CLSCTX_ALL,
    COINIT_APARTMENTTHREADED,
};
use windows::Win32::UI::Accessibility::HWINEVENTHOOK;
use windows::Win32::UI::Shell::{
    Folder2, IFolderView, IPersistFolder2, IShellBrowser, IShellFolderViewDual, IShellWindows,
    IWebBrowserApp, PathCreateFromUrlW, SHGetNameFromIDList, ShellWindows,
    SIGDN_DESKTOPABSOLUTEPARSING,
};
use windows::Win32::UI::WindowsAndMessaging::{
    GetAncestor, GetClassNameW, GetPropW, GetWindowLongPtrW, GetWindowRect,
    GetWindowThreadProcessId, IsWindow, IsWindowVisible, IsZoomed, PostMessageW, RemovePropW,
    SetForegroundWindow, SetLayeredWindowAttributes, SetPropW, SetWindowLongPtrW, SetWindowPos,
    ShowWindow, CHILDID_SELF, EVENT_OBJECT_CREATE, EVENT_OBJECT_SHOW, GA_ROOT, GWL_EXSTYLE,
    GWL_STYLE, HWND_TOP, LWA_ALPHA, OBJID_WINDOW, SWP_FRAMECHANGED, SWP_HIDEWINDOW,
    SWP_NOACTIVATE, SWP_NOSIZE, SWP_NOZORDER, SWP_SHOWWINDOW, SW_HIDE, SW_SHOW, SW_SHOWMAXIMIZED,
    WM_CLOSE, WS_EX_LAYERED, WS_EX_TOOLWINDOW, WS_VISIBLE,
};

const HOOK_PROP_NAME: PCWSTR = w!("FastExplorer_WindowHooked");
const HOOK_STATE_INSPECTING: isize = 1;
const HOOK_STATE_BYPASS: isize = 2;

// SID_STopLevelBrowser: {4C96BE40-915C-11CF-99D3-00AA004AE837}
const SID_STOP_LEVEL_BROWSER: GUID = GUID::from_u128(0x4C96BE40_915C_11CF_99D3_00AA004AE837);

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RedirectDecision {
    Redirect(String),
    Passthrough,
}

struct RedirectContext {
    hwnd_raw: isize,
    pid: u32,
    orig_rect: RECT,
    orig_ex_style: isize,
    was_visible: bool,
    was_maximized: bool,
}

pub fn is_supported_filesystem_path(path: &str) -> bool {
    let trimmed = path.trim().trim_matches('"');
    if trimmed.is_empty() {
        return false;
    }

    let bytes = trimmed.as_bytes();
    // 1. Drive path: e.g. "C:", "C:\", "C:\Users"
    if bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' {
        return bytes.len() == 2 || bytes[2] == b'\\' || bytes[2] == b'/';
    }

    // 2. UNC / WSL path: starts with "\\", not "\\?\" or "\\.\", no "::{", has non-empty host
    if let Some(rest) = trimmed.strip_prefix(r"\\") {
        if trimmed.starts_with(r"\\?\")
            || trimmed.starts_with(r"\\.\")
            || trimmed.contains("::{")
        {
            return false;
        }
        let host = rest.split(['\\', '/']).next().unwrap_or("");
        return !host.is_empty();
    }

    false
}

pub fn classify_target_path(raw: &str) -> RedirectDecision {
    let trimmed = raw.trim().trim_matches('"').trim();
    if trimmed.is_empty() {
        return RedirectDecision::Passthrough;
    }

    // Normalize leading "shell:" and trailing slashes for exact shell namespace matching
    let lower = trimmed.to_ascii_lowercase();
    let without_shell = lower.strip_prefix("shell:").unwrap_or(&lower);
    let canonical = without_shell.trim_end_matches(['\\', '/']);

    match canonical {
        "::{645ff040-5081-101b-9f08-00aa002f954e}" | "recyclebinfolder" => {
            return RedirectDecision::Redirect("shell:RecycleBinFolder".to_string());
        }
        "::{20d04fe0-3aea-1069-a2d8-08002b30309d}" | "mycomputerfolder" => {
            return RedirectDecision::Redirect("ThisPC".to_string());
        }
        "::{f874310e-b6b7-47dc-bc84-b9e6b38f5903}"
        | "::{679f85cb-0220-4080-b29b-5540cc05aab6}" => {
            return RedirectDecision::Redirect("Home".to_string());
        }
        "::{f02c1a0d-be21-4350-88b0-7367fc96ef3c}" | "networkplacesfolder" => {
            return RedirectDecision::Redirect("shell:NetworkPlacesFolder".to_string());
        }
        _ => {}
    }

    if is_supported_filesystem_path(trimmed) {
        let b = trimmed.as_bytes();
        if b.len() == 2 && b[0].is_ascii_alphabetic() && b[1] == b':' {
            return RedirectDecision::Redirect(format!("{}\\", trimmed));
        }
        return RedirectDecision::Redirect(trimmed.to_string());
    }

    RedirectDecision::Passthrough
}

fn find_ascii_case_insensitive(haystack: &str, needle: &str) -> Option<usize> {
    if needle.is_empty() || haystack.len() < needle.len() {
        return None;
    }
    let h = haystack.as_bytes();
    let n = needle.as_bytes();
    for i in 0..=h.len() - n.len() {
        if h[i..i + n.len()].eq_ignore_ascii_case(n) {
            return Some(i);
        }
    }
    None
}

fn contains_explorer_internal_switch(args: &str) -> bool {
    let lower = args.to_ascii_lowercase();
    for token in lower.split(|c: char| c.is_whitespace() || c == ',') {
        let t = token.trim_matches('"');
        if matches!(
            t,
            "/factory"
                | "-embedding"
                | "/embedding"
                | "/loadsavedwindow"
                | "/nouaccheck"
                | "/idlist"
        ) {
            return true;
        }
    }
    false
}

fn strip_leading_explorer_switches(mut s: &str) -> &str {
    loop {
        s = s.trim_start();
        if s.is_empty() {
            return s;
        }

        let lower = s.to_ascii_lowercase();
        let mut stripped = false;
        for prefix in ["/e,", "/n,", "/open,", "/separate,", "/root,"] {
            if lower.starts_with(prefix) {
                s = &s[prefix.len()..];
                stripped = true;
                break;
            }
        }
        if stripped {
            continue;
        }

        for word in ["/e", "/n", "/separate"] {
            if lower.starts_with(word) {
                let rest = &s[word.len()..];
                if rest.is_empty() || rest.starts_with(char::is_whitespace) {
                    s = rest;
                    stripped = true;
                    break;
                }
            }
        }
        if !stripped {
            break;
        }
    }
    s.trim()
}

pub fn classify_command_line(cmd_line: &str) -> Option<RedirectDecision> {
    let args = extract_args_from_command_line(cmd_line);
    if args.trim().is_empty() {
        return None;
    }

    if contains_explorer_internal_switch(&args) {
        return None;
    }

    if let Some(pos) = find_ascii_case_insensitive(&args, "/select") {
        let after = &args[pos + "/select".len()..];
        let trimmed = after.trim_start();
        let path_part = trimmed.strip_prefix(',').unwrap_or(trimmed).trim();
        let clean = path_part.trim_matches('"').trim();
        if is_supported_filesystem_path(clean) {
            return Some(RedirectDecision::Redirect(format!("/select,\"{}\"", clean)));
        }
        return Some(RedirectDecision::Passthrough);
    }

    let remaining = strip_leading_explorer_switches(&args);
    if remaining.is_empty() {
        return None;
    }

    Some(classify_target_path(remaining))
}

unsafe fn get_folder_path_from_browser(browser: &IWebBrowserApp) -> Option<String> {
    // (a) IShellFolderViewDual -> Folder -> Folder2 -> Self -> Path
    if let Ok(doc) = browser.Document() {
        if let Ok(folder_view) = doc.cast::<IShellFolderViewDual>() {
            if let Ok(folder) = folder_view.Folder() {
                if let Ok(folder2) = folder.cast::<Folder2>() {
                    if let Ok(self_item) = folder2.Self_() {
                        if let Ok(path_bstr) = self_item.Path() {
                            let p = path_bstr.to_string();
                            if !p.is_empty() {
                                return Some(p);
                            }
                        }
                    }
                }
            }
        }
    }

    // (b) IServiceProvider -> SID_STopLevelBrowser -> IShellBrowser -> IFolderView -> IPersistFolder2 -> GetCurFolder
    if let Ok(sp) = browser.cast::<IServiceProvider>() {
        if let Ok(shell_browser) = sp.QueryService::<IShellBrowser>(&SID_STOP_LEVEL_BROWSER) {
            if let Ok(shell_view) = shell_browser.QueryActiveShellView() {
                if let Ok(folder_view) = shell_view.cast::<IFolderView>() {
                    if let Ok(persist_folder) = folder_view.GetFolder::<IPersistFolder2>() {
                        if let Ok(pidl) = persist_folder.GetCurFolder() {
                            let name_res =
                                SHGetNameFromIDList(pidl, SIGDN_DESKTOPABSOLUTEPARSING);
                            CoTaskMemFree(Some(pidl as *const _));
                            if let Ok(pwstr) = name_res {
                                let p = pwstr.to_string().unwrap_or_default();
                                CoTaskMemFree(Some(pwstr.0 as *const _));
                                if !p.is_empty() {
                                    return Some(p);
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    // (c) LocationURL fallback (file:// -> local path)
    if let Ok(url_bstr) = browser.LocationURL() {
        let url = url_bstr.to_string();
        if !url.is_empty() {
            let url_w = to_wide_null(&url);
            let mut path_buf = [0u16; 2084];
            let mut path_len = path_buf.len() as u32;
            if PathCreateFromUrlW(
                PCWSTR(url_w.as_ptr()),
                PWSTR(path_buf.as_mut_ptr()),
                &mut path_len,
                0,
            )
            .is_ok()
                && path_len > 0
            {
                let p = String::from_utf16_lossy(&path_buf[..path_len as usize]);
                let p = p.trim_end_matches('\0');
                if !p.is_empty() {
                    return Some(p.to_string());
                }
            }
            return Some(url);
        }
    }

    None
}

unsafe fn get_selected_item_path(browser: &IWebBrowserApp) -> Option<String> {
    let doc = browser.Document().ok()?;
    let folder_view = doc.cast::<IShellFolderViewDual>().ok()?;
    let selected = folder_view.SelectedItems().ok()?;
    if selected.Count().unwrap_or(0) <= 0 {
        return None;
    }
    let idx0 = VARIANT::from(0i32);
    let item = selected.Item(&idx0).ok()?;
    let path_bstr = item.Path().ok()?;
    let p = path_bstr.to_string();
    if p.is_empty() { None } else { Some(p) }
}

fn resolve_via_shell_windows(hwnd: HWND) -> RedirectDecision {
    unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        struct ComGuard;
        impl Drop for ComGuard {
            fn drop(&mut self) {
                unsafe { CoUninitialize() };
            }
        }
        let _com = ComGuard;

        let mut matched_empty_count = 0;

        for _ in 0..40 {
            if !IsWindow(hwnd).as_bool() {
                break;
            }

            if let Ok(sw) = CoCreateInstance::<_, IShellWindows>(&ShellWindows, None, CLSCTX_ALL) {
                let count = sw.Count().unwrap_or(0);
                for i in 0..count {
                    let var = VARIANT::from(i);
                    if let Ok(disp) = sw.Item(&var) {
                        if let Ok(browser) = disp.cast::<IWebBrowserApp>() {
                            if let Ok(shwnd) = browser.HWND() {
                                let item_hwnd = HWND(shwnd.0 as *mut _);
                                let matched = item_hwnd == hwnd
                                    || GetAncestor(item_hwnd, GA_ROOT) == hwnd
                                    || GetAncestor(hwnd, GA_ROOT) == item_hwnd;

                                if matched {
                                    if let Some(folder_path) =
                                        get_folder_path_from_browser(&browser)
                                    {
                                        match classify_target_path(&folder_path) {
                                            RedirectDecision::Passthrough => {
                                                return RedirectDecision::Passthrough;
                                            }
                                            RedirectDecision::Redirect(normalized) => {
                                                if is_supported_filesystem_path(&normalized) {
                                                    if let Some(sel_path) =
                                                        get_selected_item_path(&browser)
                                                    {
                                                        if is_supported_filesystem_path(&sel_path) {
                                                            return RedirectDecision::Redirect(
                                                                format!(
                                                                    "/select,\"{}\"",
                                                                    sel_path
                                                                ),
                                                            );
                                                        }
                                                    }
                                                }
                                                return RedirectDecision::Redirect(normalized);
                                            }
                                        }
                                    } else {
                                        matched_empty_count += 1;
                                        if matched_empty_count >= 15 {
                                            return RedirectDecision::Passthrough;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            std::thread::sleep(Duration::from_millis(10));
        }
    }

    RedirectDecision::Passthrough
}

unsafe fn restore_explorer_window(hwnd: HWND, ctx: &RedirectContext) {
    if !IsWindow(hwnd).as_bool() {
        return;
    }

    // Mark as bypass BEFORE showing so EVENT_OBJECT_SHOW will never re-intercept it.
    let _ = SetPropW(hwnd, HOOK_PROP_NAME, HANDLE(HOOK_STATE_BYPASS as *mut _));
    let _ = SetLayeredWindowAttributes(hwnd, COLORREF(0), 255, LWA_ALPHA);
    SetWindowLongPtrW(hwnd, GWL_EXSTYLE, ctx.orig_ex_style);

    if ctx.was_visible {
        let raw_w = ctx.orig_rect.right - ctx.orig_rect.left;
        let raw_h = ctx.orig_rect.bottom - ctx.orig_rect.top;
        let (x, y, w, h) = if raw_w > 100
            && raw_h > 100
            && ctx.orig_rect.left > -10000
            && ctx.orig_rect.top > -10000
        {
            (ctx.orig_rect.left, ctx.orig_rect.top, raw_w, raw_h)
        } else {
            (100, 100, 1000, 700)
        };

        let _ = SetWindowPos(
            hwnd,
            HWND_TOP,
            x,
            y,
            w,
            h,
            SWP_FRAMECHANGED | SWP_SHOWWINDOW,
        );
        let _ = ShowWindow(
            hwnd,
            if ctx.was_maximized {
                SW_SHOWMAXIMIZED
            } else {
                SW_SHOW
            },
        );
        let _ = SetForegroundWindow(hwnd);
    }
}

fn run_redirect_worker(ctx: RedirectContext) {
    let hwnd = HWND(ctx.hwnd_raw as *mut _);

    // 1. 0ms resolution from PEB command line
    let cmd_decision = get_process_command_line(ctx.pid).and_then(|cmd| classify_command_line(&cmd));

    // 2. Fallback: IShellWindows COM polling (10ms x 40)
    let decision = match cmd_decision {
        Some(d) => d,
        None => resolve_via_shell_windows(hwnd),
    };

    unsafe {
        match decision {
            RedirectDecision::Passthrough => {
                restore_explorer_window(hwnd, &ctx);
            }
            RedirectDecision::Redirect(path) => {
                if IsWindow(hwnd).as_bool() {
                    let _ = ShowWindow(hwnd, SW_HIDE);
                    let _ = RemovePropW(hwnd, HOOK_PROP_NAME);
                    let _ = PostMessageW(hwnd, WM_CLOSE, WPARAM(0), LPARAM(0));
                }
                launch_or_activate_fast_explorer(Some(&path));
            }
        }
    }
}

pub unsafe extern "system" fn win_event_proc(
    _h_win_event_hook: HWINEVENTHOOK,
    event: u32,
    hwnd: HWND,
    id_object: i32,
    id_child: i32,
    _id_event_thread: u32,
    _dwms_event_time: u32,
) {
    if hwnd.0.is_null() || id_object != OBJID_WINDOW.0 || id_child != CHILDID_SELF as i32 {
        return;
    }
    if event != EVENT_OBJECT_CREATE && event != EVENT_OBJECT_SHOW {
        return;
    }

    let mut class_buf = [0u16; 256];
    let len = GetClassNameW(hwnd, &mut class_buf);
    if len <= 0 {
        return;
    }
    let class_name = String::from_utf16_lossy(&class_buf[..len as usize]);
    if !class_name.eq_ignore_ascii_case("CabinetWClass")
        && !class_name.eq_ignore_ascii_case("ExploreWClass")
    {
        return;
    }

    if !is_default_explorer_enabled() {
        return;
    }

    let existing_prop = GetPropW(hwnd, HOOK_PROP_NAME);
    if !existing_prop.0.is_null() {
        return;
    }

    let orig_style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    let is_visible = IsWindowVisible(hwnd).as_bool() || (orig_style & WS_VISIBLE.0 as isize) != 0;
    if event == EVENT_OBJECT_CREATE && !is_visible {
        return;
    }

    let was_visible = is_visible || event == EVENT_OBJECT_SHOW;
    let was_maximized = IsZoomed(hwnd).as_bool();

    let _ = SetPropW(hwnd, HOOK_PROP_NAME, HANDLE(HOOK_STATE_INSPECTING as *mut _));

    let mut orig_rect = RECT::default();
    let _ = GetWindowRect(hwnd, &mut orig_rect);
    let orig_ex_style = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);

    // Zero-flicker offscreen + transparent + hidden
    let _ = SetWindowPos(
        hwnd,
        HWND::default(),
        -32000,
        -32000,
        0,
        0,
        SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOSIZE | SWP_HIDEWINDOW,
    );
    SetWindowLongPtrW(
        hwnd,
        GWL_EXSTYLE,
        orig_ex_style | WS_EX_LAYERED.0 as isize | WS_EX_TOOLWINDOW.0 as isize,
    );
    let _ = SetLayeredWindowAttributes(hwnd, COLORREF(0), 0, LWA_ALPHA);
    let _ = ShowWindow(hwnd, SW_HIDE);

    let mut pid: u32 = 0;
    GetWindowThreadProcessId(hwnd, Some(&mut pid));

    let ctx = RedirectContext {
        hwnd_raw: hwnd.0 as isize,
        pid,
        orig_rect,
        orig_ex_style,
        was_visible,
        was_maximized,
    };

    let _ = std::thread::spawn(move || run_redirect_worker(ctx));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_control_panel_and_applets_passthrough() {
        assert_eq!(
            classify_target_path("::{26EE0668-A00A-44D7-9371-BEB064C98683}"),
            RedirectDecision::Passthrough
        );
        assert_eq!(
            classify_target_path(r"::{26EE0668-A00A-44D7-9371-BEB064C98683}\0"),
            RedirectDecision::Passthrough
        );
        assert_eq!(
            classify_target_path("::{21EC2020-3AEA-1069-A2DD-08002B30309D}"),
            RedirectDecision::Passthrough
        );
        // Network Connections
        assert_eq!(
            classify_target_path(
                r"::{21EC2020-3AEA-1069-A2DD-08002B30309D}\::{7007ACC7-3202-11D1-AAD2-00805FC1270E}"
            ),
            RedirectDecision::Passthrough
        );
        // Windows Tools
        assert_eq!(
            classify_target_path(
                r"::{26EE0668-A00A-44D7-9371-BEB064C98683}\5\::{D20EA4E1-3957-11D2-A40B-0C5020524153}"
            ),
            RedirectDecision::Passthrough
        );
        // Programs and Features / Printers / GodMode / AppsFolder / Libraries / search-ms / MTP
        assert_eq!(
            classify_target_path("::{7b81be6a-ce2b-4676-a29e-eb907a5126c5}"),
            RedirectDecision::Passthrough
        );
        assert_eq!(
            classify_target_path("::{A8A91A66-3A7D-4424-8D24-04E180695C7A}"),
            RedirectDecision::Passthrough
        );
        assert_eq!(
            classify_target_path("::{ED7BA470-8E54-465E-825C-99712043E01C}"),
            RedirectDecision::Passthrough
        );
        assert_eq!(
            classify_target_path("shell:AppsFolder"),
            RedirectDecision::Passthrough
        );
        assert_eq!(
            classify_target_path("::{031E4825-7B94-4DC3-B131-E946B44C8DD5}"),
            RedirectDecision::Passthrough
        );
        assert_eq!(
            classify_target_path("search-ms:displayname=Search&crumb=test"),
            RedirectDecision::Passthrough
        );
        assert_eq!(
            classify_target_path(r"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}\\\?\usb#vid_1234"),
            RedirectDecision::Passthrough
        );
    }

    #[test]
    fn test_supported_shell_namespaces_redirect() {
        assert_eq!(
            classify_target_path("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"),
            RedirectDecision::Redirect("ThisPC".to_string())
        );
        assert_eq!(
            classify_target_path("shell:MyComputerFolder"),
            RedirectDecision::Redirect("ThisPC".to_string())
        );
        assert_eq!(
            classify_target_path("::{645FF040-5081-101B-9F08-00AA002F954E}"),
            RedirectDecision::Redirect("shell:RecycleBinFolder".to_string())
        );
        assert_eq!(
            classify_target_path("shell:RecycleBinFolder"),
            RedirectDecision::Redirect("shell:RecycleBinFolder".to_string())
        );
        assert_eq!(
            classify_target_path("::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}"),
            RedirectDecision::Redirect("Home".to_string())
        );
        assert_eq!(
            classify_target_path("::{679F85CB-0220-4080-B29B-5540CC05AAB6}"),
            RedirectDecision::Redirect("Home".to_string())
        );
        assert_eq!(
            classify_target_path("::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}"),
            RedirectDecision::Redirect("shell:NetworkPlacesFolder".to_string())
        );
        assert_eq!(
            classify_target_path("shell:NetworkPlacesFolder"),
            RedirectDecision::Redirect("shell:NetworkPlacesFolder".to_string())
        );
    }

    #[test]
    fn test_filesystem_paths_redirect() {
        assert_eq!(
            classify_target_path(r"C:\Users\Test"),
            RedirectDecision::Redirect(r"C:\Users\Test".to_string())
        );
        assert_eq!(
            classify_target_path("D:"),
            RedirectDecision::Redirect(r"D:\".to_string())
        );
        assert_eq!(
            classify_target_path(r"\\wsl.localhost\Ubuntu\home"),
            RedirectDecision::Redirect(r"\\wsl.localhost\Ubuntu\home".to_string())
        );
        assert_eq!(
            classify_target_path(r"\\server\share"),
            RedirectDecision::Redirect(r"\\server\share".to_string())
        );
    }

    #[test]
    fn test_classify_command_line() {
        assert_eq!(
            classify_command_line(r"C:\Windows\explorer.exe /factory,{75dff2b7-6936-4c06-a8bb-676a7b00b24b} -Embedding"),
            None
        );
        assert_eq!(
            classify_command_line(r"explorer.exe"),
            None
        );
        assert_eq!(
            classify_command_line(r#"C:\Windows\explorer.exe /root,::{26EE0668-A00A-44D7-9371-BEB064C98683}"#),
            Some(RedirectDecision::Passthrough)
        );
        assert_eq!(
            classify_command_line(r#"C:\Windows\explorer.exe /e,"C:\Users\Test""#),
            Some(RedirectDecision::Redirect(r"C:\Users\Test".to_string()))
        );
        assert_eq!(
            classify_command_line(r#"C:\Windows\explorer.exe /select,"C:\Temp\a.txt""#),
            Some(RedirectDecision::Redirect(r#"/select,"C:\Temp\a.txt""#.to_string()))
        );
        assert_eq!(
            classify_command_line(r#"C:\Windows\explorer.exe /select,::{26EE0668-A00A-44D7-9371-BEB064C98683}"#),
            Some(RedirectDecision::Passthrough)
        );
    }
}

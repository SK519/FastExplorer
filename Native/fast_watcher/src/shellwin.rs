//! Registers lightweight shell browser windows in `IShellWindows` so `SHOpenFolderAndSelectItems`
//! ("Show in folder" in browsers, chat apps, IDEs, etc.) resolves cleanly and forwards `/select,"<path>"`
//! to the configured target file manager without the 20-second Windows shell hang.

use crate::process::launch_or_activate_fast_explorer;
use std::cell::RefCell;
use std::ffi::c_void;
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use windows::core::{implement, w, GUID, HRESULT, Interface, PCWSTR, PWSTR, Result, VARIANT, BSTR};
use windows::Win32::Foundation::{
    BOOL, E_FAIL, E_INVALIDARG, E_NOTIMPL, HWND, LPARAM, LRESULT, RECT, VARIANT_TRUE, WPARAM,
};
use windows::Win32::System::Com::{
    CoCreateInstance, CoTaskMemFree, IBindCtx, IDispatch, IDispatch_Impl, IServiceProvider,
    IServiceProvider_Impl, IStream, ITypeInfo, CLSCTX_ALL, DISPATCH_FLAGS, DISPPARAMS, EXCEPINFO,
};
use windows::Win32::System::Ole::{IOleWindow_Impl, OLECMDEXECOPT, OLECMDF, OLECMDID, OLEMENUGROUPWIDTHS, READYSTATE};
use windows::Win32::System::Variant::InitVariantFromBuffer;
use windows::Win32::UI::Controls::{LPFNSVADDPROPSHEETPAGE, TBBUTTON};
use windows::Win32::UI::Shell::Common::ITEMIDLIST;
use windows::Win32::UI::Shell::{
    FOLDERID_Desktop, FOLDERID_Documents, FOLDERID_Downloads, FOLDERID_Music, FOLDERID_Pictures,
    FOLDERID_Videos, ILCombine, ILFree, ILGetSize, IShellBrowser, IShellBrowser_Impl, IShellView,
    IShellView_Impl, IShellWindows, IWebBrowser2, IWebBrowser2_Impl, IWebBrowserApp_Impl,
    IWebBrowser_Impl, SHGetDesktopFolder, SHGetKnownFolderPath, SHGetNameFromIDList,
    SHParseDisplayName, ShellWindows, FOLDERSETTINGS, KF_FLAG_DEFAULT, SIGDN_FILESYSPATH,
    SWC_BROWSER, _SVGIO,
};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, PostMessageW, RegisterClassW, CS_NOCLOSE,
    HMENU, MSG, WM_APP, WM_COPYDATA, WNDCLASSW, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_POPUP,
};
use windows::Win32::System::DataExchange::COPYDATASTRUCT;

pub const HOST_WINDOW_CLASS: PCWSTR = w!("FastExplorerWatcher_ShellHost");
pub const COPYDATA_SET_ACTIVE_DIR: usize = 0x4645_5344; // "FESD"
const WM_SHELL_SELECT: u32 = WM_APP + 61;

struct Reg {
    sw: IShellWindows,
    cookie: i32,
    live: bool,
}

thread_local! {
    static HOST_HWND: std::cell::Cell<isize> = const { std::cell::Cell::new(0) };
    static REG: RefCell<Vec<Reg>> = const { RefCell::new(Vec::new()) };
    static LIVE_DIRS: RefCell<Vec<String>> = const { RefCell::new(Vec::new()) };
}

fn nope<T>() -> Result<T> {
    Err(E_NOTIMPL.into())
}

fn wide(s: &std::ffi::OsStr) -> Vec<u16> {
    s.encode_wide().chain([0]).collect()
}

pub fn norm_dir_key(s: &str) -> String {
    let low = s.replace('/', "\\").to_ascii_lowercase();
    let trimmed = low.trim_end_matches('\\');
    if trimmed.len() == 2 && trimmed.as_bytes()[1] == b':' {
        format!("{trimmed}\\")
    } else if trimmed.is_empty() && !low.is_empty() {
        "\\".into()
    } else {
        trimmed.to_string()
    }
}

fn url_for_dir(dir: &str) -> String {
    format!("file:///{}", dir.replace('\\', "/"))
}

unsafe fn pidl_to_variant(pidl: *const ITEMIDLIST) -> Option<VARIANT> {
    let size = ILGetSize(Some(pidl));
    if size == 0 {
        return None;
    }
    InitVariantFromBuffer(pidl as *const c_void, size).ok()
}

fn pidl_variant(dir: &Path, desktop_pidl: bool) -> Option<VARIANT> {
    unsafe {
        let mut pidl = std::ptr::null_mut();
        if desktop_pidl {
            let mut path = dir.to_path_buf();
            path.push("");
            let mut name = wide(path.as_os_str());
            SHGetDesktopFolder()
                .ok()?
                .ParseDisplayName(
                    HWND::default(),
                    None::<&IBindCtx>,
                    PWSTR(name.as_mut_ptr()),
                    None,
                    &mut pidl,
                    std::ptr::null_mut(),
                )
                .ok()?;
        } else {
            let name = wide(dir.as_os_str());
            SHParseDisplayName(PCWSTR(name.as_ptr()), None, &mut pidl, 0, None).ok()?;
        }
        let variant = pidl_to_variant(pidl);
        CoTaskMemFree(Some(pidl as *const c_void));
        variant
    }
}

fn register_dir_entry(hwnd: isize, dir: &Path, live: bool, desktop_pidl: bool) -> Result<()> {
    unsafe {
        let location = pidl_variant(dir, desktop_pidl).ok_or(E_INVALIDARG)?;
        let sw: IShellWindows = CoCreateInstance(&ShellWindows, None, CLSCTX_ALL)?;
        let dir_str = dir.to_string_lossy().into_owned();
        let me: IWebBrowser2 = Browser {
            host_hwnd: hwnd,
            dir: dir_str,
        }
        .into();
        let cookie = sw.Register(&me.cast::<IDispatch>()?, hwnd as i32, SWC_BROWSER)?;
        if let Err(err) = sw.OnNavigate(cookie, &location) {
            let _ = sw.Revoke(cookie);
            return Err(err);
        }
        REG.with_borrow_mut(|r| r.push(Reg { sw, cookie, live }));
    }
    Ok(())
}

unsafe extern "system" fn host_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match msg {
        WM_SHELL_SELECT => {
            if lparam.0 != 0 {
                let path = Box::from_raw(lparam.0 as *mut PathBuf);
                let arg = format!("/select,\"{}\"", path.display());
                std::thread::spawn(move || {
                    launch_or_activate_fast_explorer(Some(&arg));
                });
            }
            LRESULT(0)
        }
        WM_COPYDATA => {
            let cds = &*(lparam.0 as *const COPYDATASTRUCT);
            if cds.dwData == COPYDATA_SET_ACTIVE_DIR && !cds.lpData.is_null() && cds.cbData > 0 {
                let len = (cds.cbData as usize) / 2;
                let slice = std::slice::from_raw_parts(cds.lpData as *const u16, len);
                let end = slice.iter().position(|&c| c == 0).unwrap_or(slice.len());
                let raw = String::from_utf16_lossy(&slice[..end]);
                let dirs: Vec<String> = raw
                    .lines()
                    .map(|l| l.trim())
                    .filter(|l| !l.is_empty() && Path::new(l).is_dir())
                    .map(|l| l.to_string())
                    .collect();
                update_live_dirs(&dirs);
                return LRESULT(1);
            }
            DefWindowProcW(hwnd, msg, wparam, lparam)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

fn ensure_host_window() -> Option<HWND> {
    let existing = HOST_HWND.with(|h| h.get());
    if existing != 0 {
        return Some(HWND(existing as *mut c_void));
    }
    unsafe {
        let wc = WNDCLASSW {
            style: CS_NOCLOSE,
            lpfnWndProc: Some(host_wnd_proc),
            lpszClassName: HOST_WINDOW_CLASS,
            ..Default::default()
        };
        RegisterClassW(&wc);
        let hwnd = CreateWindowExW(
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            HOST_WINDOW_CLASS,
            w!(""),
            WS_POPUP,
            0,
            0,
            0,
            0,
            None,
            None,
            None,
            None,
        )
        .ok()?;
        HOST_HWND.with(|h| h.set(hwnd.0 as isize));
        Some(hwnd)
    }
}

fn common_known_dirs() -> Vec<PathBuf> {
    let ids = [
        &FOLDERID_Desktop,
        &FOLDERID_Downloads,
        &FOLDERID_Documents,
        &FOLDERID_Pictures,
        &FOLDERID_Music,
        &FOLDERID_Videos,
    ];
    let mut dirs = Vec::new();
    unsafe {
        for id in ids {
            if let Ok(pwstr) = SHGetKnownFolderPath(id, KF_FLAG_DEFAULT, None) {
                if let Ok(s) = pwstr.to_string() {
                    let p = PathBuf::from(s);
                    if p.is_dir() {
                        dirs.push(p);
                    }
                }
                CoTaskMemFree(Some(pwstr.0 as *const c_void));
            }
        }
    }
    dirs
}

pub fn register_resident() {
    let Some(hwnd) = ensure_host_window() else {
        return;
    };
    let already_has_resident = REG.with_borrow(|r| r.iter().any(|e| !e.live));
    if already_has_resident {
        return;
    }

    for dir in common_known_dirs() {
        for desktop_pidl in [false, true] {
            let _ = register_dir_entry(hwnd.0 as isize, &dir, false, desktop_pidl);
        }
    }
}

pub fn update_live_dirs(dirs: &[String]) {
    let Some(hwnd) = ensure_host_window() else {
        return;
    };
    let normalized_new: Vec<String> = dirs
        .iter()
        .map(|d| d.trim().to_string())
        .filter(|d| !d.is_empty() && Path::new(d).is_dir())
        .collect();

    let unchanged = LIVE_DIRS.with_borrow(|prev| *prev == normalized_new);
    if unchanged {
        return;
    }
    LIVE_DIRS.with_borrow_mut(|prev| *prev = normalized_new.clone());

    REG.with_borrow_mut(|entries| {
        let mut i = 0;
        while i < entries.len() {
            if entries[i].live {
                let entry = entries.remove(i);
                let _ = unsafe { entry.sw.Revoke(entry.cookie) };
            } else {
                i += 1;
            }
        }
    });

    for dir in &normalized_new {
        for desktop_pidl in [false, true] {
            let _ = register_dir_entry(hwnd.0 as isize, Path::new(dir), true, desktop_pidl);
        }
    }
}

pub fn revoke_all() {
    REG.with_borrow_mut(|entries| {
        for entry in entries.drain(..) {
            let _ = unsafe { entry.sw.Revoke(entry.cookie) };
        }
    });
    LIVE_DIRS.with_borrow_mut(|d| d.clear());
}

pub fn shutdown() {
    revoke_all();
    let h = HOST_HWND.with(|cell| cell.replace(0));
    if h != 0 {
        let _ = unsafe { DestroyWindow(HWND(h as *mut c_void)) };
    }
}

#[implement(IWebBrowser2)]
struct Browser {
    host_hwnd: isize,
    dir: String,
}

#[implement(IDispatch, IServiceProvider)]
struct Doc {
    host_hwnd: isize,
    dir: String,
}

#[implement(IShellBrowser)]
struct ShellBrowserImpl {
    host_hwnd: isize,
    dir: String,
}

#[implement(IShellView)]
struct View {
    host_hwnd: isize,
    dir: String,
}

impl IDispatch_Impl for Browser_Impl {
    fn GetTypeInfoCount(&self) -> Result<u32> {
        Ok(0)
    }
    fn GetTypeInfo(&self, _: u32, _: u32) -> Result<ITypeInfo> {
        nope()
    }
    fn GetIDsOfNames(&self, _: *const GUID, _: *const PCWSTR, _: u32, _: u32, _: *mut i32) -> Result<()> {
        nope()
    }
    fn Invoke(
        &self,
        _: i32,
        _: *const GUID,
        _: u32,
        _: DISPATCH_FLAGS,
        _: *const DISPPARAMS,
        _: *mut VARIANT,
        _: *mut EXCEPINFO,
        _: *mut u32,
    ) -> Result<()> {
        nope()
    }
}

impl IWebBrowser_Impl for Browser_Impl {
    fn GoBack(&self) -> Result<()> { nope() }
    fn GoForward(&self) -> Result<()> { nope() }
    fn GoHome(&self) -> Result<()> { nope() }
    fn GoSearch(&self) -> Result<()> { nope() }
    fn Navigate(&self, _: &BSTR, _: *const VARIANT, _: *const VARIANT, _: *const VARIANT, _: *const VARIANT) -> Result<()> { nope() }
    fn Refresh(&self) -> Result<()> { Ok(()) }
    fn Refresh2(&self, _: *const VARIANT) -> Result<()> { Ok(()) }
    fn Stop(&self) -> Result<()> { Ok(()) }
    fn Application(&self) -> Result<IDispatch> { nope() }
    fn Parent(&self) -> Result<IDispatch> { nope() }
    fn Container(&self) -> Result<IDispatch> { nope() }
    fn Document(&self) -> Result<IDispatch> {
        Ok(Doc {
            host_hwnd: self.host_hwnd,
            dir: self.dir.clone(),
        }
        .into())
    }
    fn TopLevelContainer(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn Type(&self) -> Result<BSTR> { nope() }
    fn Left(&self) -> Result<i32> { nope() }
    fn SetLeft(&self, _: i32) -> Result<()> { nope() }
    fn Top(&self) -> Result<i32> { nope() }
    fn SetTop(&self, _: i32) -> Result<()> { nope() }
    fn Width(&self) -> Result<i32> { nope() }
    fn SetWidth(&self, _: i32) -> Result<()> { nope() }
    fn Height(&self) -> Result<i32> { nope() }
    fn SetHeight(&self, _: i32) -> Result<()> { nope() }
    fn LocationName(&self) -> Result<BSTR> {
        Ok(BSTR::from(url_for_dir(&self.dir)))
    }
    fn LocationURL(&self) -> Result<BSTR> {
        Ok(BSTR::from(url_for_dir(&self.dir)))
    }
    fn Busy(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
}

impl IWebBrowserApp_Impl for Browser_Impl {
    fn Quit(&self) -> Result<()> { nope() }
    fn ClientToWindow(&self, _: *mut i32, _: *mut i32) -> Result<()> { nope() }
    fn PutProperty(&self, _: &BSTR, _: &VARIANT) -> Result<()> { nope() }
    fn GetProperty(&self, _: &BSTR) -> Result<VARIANT> { nope() }
    fn Name(&self) -> Result<BSTR> { nope() }
    fn HWND(&self) -> Result<windows::Win32::Foundation::SHANDLE_PTR> {
        Ok(windows::Win32::Foundation::SHANDLE_PTR(self.host_hwnd))
    }
    fn FullName(&self) -> Result<BSTR> { nope() }
    fn Path(&self) -> Result<BSTR> { nope() }
    fn Visible(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> {
        Ok(VARIANT_TRUE)
    }
    fn SetVisible(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn StatusBar(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetStatusBar(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn StatusText(&self) -> Result<BSTR> { nope() }
    fn SetStatusText(&self, _: &BSTR) -> Result<()> { nope() }
    fn ToolBar(&self) -> Result<i32> { nope() }
    fn SetToolBar(&self, _: i32) -> Result<()> { nope() }
    fn MenuBar(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetMenuBar(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn FullScreen(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetFullScreen(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
}

impl IWebBrowser2_Impl for Browser_Impl {
    fn Navigate2(&self, _: *const VARIANT, _: *const VARIANT, _: *const VARIANT, _: *const VARIANT, _: *const VARIANT) -> Result<()> { nope() }
    fn QueryStatusWB(&self, _: OLECMDID) -> Result<OLECMDF> { nope() }
    fn ExecWB(&self, _: OLECMDID, _: OLECMDEXECOPT, _: *const VARIANT, _: *mut VARIANT) -> Result<()> { nope() }
    fn ShowBrowserBar(&self, _: *const VARIANT, _: *const VARIANT, _: *const VARIANT) -> Result<()> { nope() }
    fn ReadyState(&self) -> Result<READYSTATE> { nope() }
    fn Offline(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetOffline(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn Silent(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetSilent(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn RegisterAsBrowser(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetRegisterAsBrowser(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn RegisterAsDropTarget(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetRegisterAsDropTarget(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn TheaterMode(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetTheaterMode(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn AddressBar(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetAddressBar(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
    fn Resizable(&self) -> Result<windows::Win32::Foundation::VARIANT_BOOL> { nope() }
    fn SetResizable(&self, _: windows::Win32::Foundation::VARIANT_BOOL) -> Result<()> { nope() }
}

impl IDispatch_Impl for Doc_Impl {
    fn GetTypeInfoCount(&self) -> Result<u32> {
        Ok(0)
    }
    fn GetTypeInfo(&self, _: u32, _: u32) -> Result<ITypeInfo> {
        nope()
    }
    fn GetIDsOfNames(&self, _: *const GUID, _: *const PCWSTR, _: u32, _: u32, _: *mut i32) -> Result<()> {
        nope()
    }
    fn Invoke(
        &self,
        _: i32,
        _: *const GUID,
        _: u32,
        _: DISPATCH_FLAGS,
        _: *const DISPPARAMS,
        _: *mut VARIANT,
        _: *mut EXCEPINFO,
        _: *mut u32,
    ) -> Result<()> {
        nope()
    }
}

impl IServiceProvider_Impl for Doc_Impl {
    fn QueryService(&self, _svc: *const GUID, riid: *const GUID, out: *mut *mut c_void) -> Result<()> {
        let sb: IShellBrowser = ShellBrowserImpl {
            host_hwnd: self.host_hwnd,
            dir: self.dir.clone(),
        }
        .into();
        if unsafe { sb.query(&*riid, out) }.is_ok() {
            return Ok(());
        }
        let v: IShellView = View {
            host_hwnd: self.host_hwnd,
            dir: self.dir.clone(),
        }
        .into();
        unsafe { v.query(&*riid, out).ok() }
    }
}

impl IOleWindow_Impl for ShellBrowserImpl_Impl {
    fn GetWindow(&self) -> Result<HWND> {
        Ok(HWND(self.host_hwnd as *mut c_void))
    }
    fn ContextSensitiveHelp(&self, _: BOOL) -> Result<()> {
        Ok(())
    }
}

impl IShellBrowser_Impl for ShellBrowserImpl_Impl {
    fn InsertMenusSB(&self, _: HMENU, _: *mut OLEMENUGROUPWIDTHS) -> Result<()> { nope() }
    fn SetMenuSB(&self, _: HMENU, _: isize, _: HWND) -> Result<()> { Ok(()) }
    fn RemoveMenusSB(&self, _: HMENU) -> Result<()> { Ok(()) }
    fn SetStatusTextSB(&self, _: &PCWSTR) -> Result<()> { Ok(()) }
    fn EnableModelessSB(&self, _: BOOL) -> Result<()> { Ok(()) }
    fn TranslateAcceleratorSB(&self, _: *const MSG, _: u16) -> Result<()> { nope() }
    fn BrowseObject(&self, _: *const ITEMIDLIST, _: u32) -> Result<()> { nope() }
    fn GetViewStateStream(&self, _: u32) -> Result<IStream> { nope() }
    fn GetControlWindow(&self, _: u32) -> Result<HWND> { nope() }
    fn SendControlMsg(&self, _: u32, _: u32, _: WPARAM, _: LPARAM, _: *mut LRESULT) -> Result<()> { nope() }
    fn QueryActiveShellView(&self) -> Result<IShellView> {
        Ok(View {
            host_hwnd: self.host_hwnd,
            dir: self.dir.clone(),
        }
        .into())
    }
    fn OnViewWindowActive(&self, _: Option<&IShellView>) -> Result<()> { Ok(()) }
    fn SetToolbarItems(&self, _: *const TBBUTTON, _: u32, _: u32) -> Result<()> { Ok(()) }
}

impl IOleWindow_Impl for View_Impl {
    fn GetWindow(&self) -> Result<HWND> {
        Ok(HWND(self.host_hwnd as *mut c_void))
    }
    fn ContextSensitiveHelp(&self, _: BOOL) -> Result<()> {
        Ok(())
    }
}

impl IShellView_Impl for View_Impl {
    fn TranslateAccelerator(&self, _: *const MSG) -> HRESULT {
        E_NOTIMPL
    }
    fn EnableModeless(&self, _: BOOL) -> Result<()> {
        Ok(())
    }
    fn UIActivate(&self, _: u32) -> Result<()> {
        Ok(())
    }
    fn Refresh(&self) -> Result<()> {
        Ok(())
    }
    fn CreateViewWindow(
        &self,
        _: Option<&IShellView>,
        _: *const FOLDERSETTINGS,
        _: Option<&IShellBrowser>,
        _: *const RECT,
    ) -> Result<HWND> {
        nope()
    }
    fn DestroyViewWindow(&self) -> Result<()> {
        Ok(())
    }
    fn GetCurrentInfo(&self) -> Result<FOLDERSETTINGS> {
        nope()
    }
    fn AddPropertySheetPages(&self, _: u32, _: LPFNSVADDPROPSHEETPAGE, _: LPARAM) -> Result<()> {
        nope()
    }
    fn SaveViewState(&self) -> Result<()> {
        Ok(())
    }
    fn SelectItem(&self, pidl: *const ITEMIDLIST, _flags: u32) -> Result<()> {
        let path = item_path(pidl, &self.dir).ok_or(E_FAIL)?;
        unsafe {
            PostMessageW(
                HWND(self.host_hwnd as *mut c_void),
                WM_SHELL_SELECT,
                WPARAM(0),
                LPARAM(Box::into_raw(Box::new(path)) as isize),
            )?;
        }
        Ok(())
    }
    fn GetItemObject(&self, _: &_SVGIO, _: *const GUID, _: *mut *mut c_void) -> Result<()> {
        nope()
    }
}

fn item_path(pidl: *const ITEMIDLIST, dir: &str) -> Option<PathBuf> {
    let name = |p: *const ITEMIDLIST| unsafe {
        let s = SHGetNameFromIDList(p, SIGDN_FILESYSPATH).ok()?;
        let r = s.to_string().ok();
        CoTaskMemFree(Some(s.0 as *const c_void));
        r.map(PathBuf::from)
    };
    let dir_key = norm_dir_key(dir);
    if let Some(abs) = name(pidl) {
        if abs
            .parent()
            .is_some_and(|d| norm_dir_key(&d.to_string_lossy()) == dir_key)
        {
            return Some(abs);
        }
    }
    let w_dir = wide(std::ffi::OsStr::new(dir));
    let joined = unsafe {
        let mut base = std::ptr::null_mut();
        SHParseDisplayName(PCWSTR(w_dir.as_ptr()), None, &mut base, 0, None)
            .ok()
            .and_then(|_| {
                let abs = ILCombine(Some(base), Some(pidl));
                let p = name(abs);
                ILFree(Some(abs));
                CoTaskMemFree(Some(base as *const c_void));
                p
            })
    };
    joined
        .filter(|p| {
            p.parent()
                .is_some_and(|d| norm_dir_key(&d.to_string_lossy()) == dir_key)
                || p.exists()
        })
        .or_else(|| name(pidl))
}

#[cfg(test)]
mod tests {
    use super::norm_dir_key;

    #[test]
    fn dir_keys_ignore_trailing_slashes_except_drive_root() {
        assert_eq!(norm_dir_key(r"C:\"), r"c:\");
        assert_eq!(norm_dir_key(r"c:/"), r"c:\");
        assert_eq!(norm_dir_key(r"D:\Games\"), r"d:\games");
        assert_eq!(norm_dir_key(r"d:/games"), r"d:\games");
    }
}

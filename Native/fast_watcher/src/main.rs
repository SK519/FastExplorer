#![windows_subsystem = "windows"]

mod config;
mod keyboard;
mod process;
mod redirect;
mod shellwin;

use std::sync::atomic::Ordering;
use windows::core::w;
use windows::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS, HWND};
use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_APARTMENTTHREADED};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::Threading::{
    CreateMutexW, GetCurrentProcess, ReleaseMutex, SetPriorityClass, ABOVE_NORMAL_PRIORITY_CLASS,
};
use windows::Win32::UI::Accessibility::{SetWinEventHook, UnhookWinEvent};
use windows::Win32::UI::WindowsAndMessaging::{
    DispatchMessageW, GetMessageW, KillTimer, SetTimer, SetWindowsHookExW, TranslateMessage,
    UnhookWindowsHookEx, EVENT_OBJECT_CREATE, EVENT_OBJECT_SHOW, MSG, WH_KEYBOARD_LL,
    WINEVENT_OUTOFCONTEXT, WINEVENT_SKIPOWNPROCESS, WM_TIMER,
};

fn sync_shell_windows_state() {
    if config::is_shell_windows_enabled() && config::is_default_explorer_enabled() {
        shellwin::register_resident();
    } else {
        shellwin::revoke_all();
    }
}

fn main() {
    unsafe {
        let Ok(h_mutex) = CreateMutexW(None, true, w!("FastExplorerWatcherMutex_Global")) else {
            return;
        };
        if GetLastError() == ERROR_ALREADY_EXISTS {
            let _ = CloseHandle(h_mutex);
            return;
        }

        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        let _ = SetPriorityClass(GetCurrentProcess(), ABOVE_NORMAL_PRIORITY_CLASS);

        config::clean_disabled_hotkeys();
        if config::is_capslock_blocking_enabled() {
            keyboard::ensure_capslock_off();
        }

        let h_inst = GetModuleHandleW(None).unwrap_or_default();
        let h_kb_hook = SetWindowsHookExW(
            WH_KEYBOARD_LL,
            Some(keyboard::low_level_keyboard_proc),
            h_inst,
            0,
        )
        .ok();
        if let Some(h) = h_kb_hook {
            keyboard::HOOK_HANDLE.store(h.0 as isize, Ordering::Relaxed);
        }

        let h_win_event = SetWinEventHook(
            EVENT_OBJECT_CREATE,
            EVENT_OBJECT_SHOW,
            None,
            Some(redirect::win_event_proc),
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS,
        );

        sync_shell_windows_state();
        let timer_id = SetTimer(None, 1, 2000, None);
        let kb_refresh_timer_id = SetTimer(None, 2, 15000, None);

        std::thread::spawn(|| {
            std::thread::sleep(std::time::Duration::from_secs(3));
            if config::is_resident_prewarm_enabled() {
                process::prewarm_fast_explorer_background();
            }
        });

        let mut msg = MSG::default();
        while GetMessageW(&mut msg, HWND::default(), 0, 0).as_bool() {
            if msg.message == WM_TIMER {
                if msg.wParam.0 == 1 {
                    sync_shell_windows_state();
                } else if msg.wParam.0 == 2 && config::is_default_explorer_enabled() {
                    if let Ok(new_hook) = SetWindowsHookExW(
                        WH_KEYBOARD_LL,
                        Some(keyboard::low_level_keyboard_proc),
                        h_inst,
                        0,
                    ) {
                        let old = keyboard::HOOK_HANDLE.swap(new_hook.0 as isize, Ordering::Relaxed);
                        if old != 0 {
                            let _ = UnhookWindowsHookEx(windows::Win32::UI::WindowsAndMessaging::HHOOK(old as *mut _));
                        }
                    }
                }
            }
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }

        if timer_id != 0 {
            let _ = KillTimer(None, timer_id);
        }
        if kb_refresh_timer_id != 0 {
            let _ = KillTimer(None, kb_refresh_timer_id);
        }
        shellwin::shutdown();

        if !h_win_event.is_invalid() {
            let _ = UnhookWinEvent(h_win_event);
        }
        let active_kb_hook = keyboard::HOOK_HANDLE.swap(0, Ordering::Relaxed);
        if active_kb_hook != 0 {
            let _ = UnhookWindowsHookEx(windows::Win32::UI::WindowsAndMessaging::HHOOK(
                active_kb_hook as *mut _,
            ));
        }

        config::clean_disabled_hotkeys();

        let _ = ReleaseMutex(h_mutex);
        let _ = CloseHandle(h_mutex);
        CoUninitialize();
    }
}

#![windows_subsystem = "windows"]

use std::ffi::OsStr;
use std::os::windows::ffi::OsStrExt;
use std::path::PathBuf;
use std::ptr::{null, null_mut};

type Handle = *mut core::ffi::c_void;
type Bool = i32;
type Dword = u32;

const INVALID_HANDLE_VALUE: Handle = -1isize as Handle;
const GENERIC_WRITE: Dword = 0x4000_0000;
const OPEN_EXISTING: Dword = 3;
const ERROR_FILE_NOT_FOUND: Dword = 2;
const ERROR_PIPE_BUSY: Dword = 231;
const INFINITE: Dword = 0xFFFF_FFFF;
const ASFW_ANY: i32 = -1;

#[repr(C)]
struct StartupInfoW {
    cb: Dword,
    lp_reserved: *mut u16,
    lp_desktop: *mut u16,
    lp_title: *mut u16,
    dw_x: Dword,
    dw_y: Dword,
    dw_x_size: Dword,
    dw_y_size: Dword,
    dw_x_count_chars: Dword,
    dw_y_count_chars: Dword,
    dw_fill_attribute: Dword,
    dw_flags: Dword,
    w_show_window: u16,
    cb_reserved2: u16,
    lp_reserved2: *mut u8,
    h_std_input: Handle,
    h_std_output: Handle,
    h_std_error: Handle,
}

#[repr(C)]
struct ProcessInformation {
    h_process: Handle,
    h_thread: Handle,
    dw_process_id: Dword,
    dw_thread_id: Dword,
}

#[link(name = "kernel32")]
extern "system" {
    fn GetModuleFileNameW(h_module: Handle, lp_filename: *mut u16, n_size: Dword) -> Dword;
    fn GetCommandLineW() -> *const u16;
    fn CreateFileW(
        lp_file_name: *const u16,
        dw_desired_access: Dword,
        dw_share_mode: Dword,
        lp_security_attributes: *const core::ffi::c_void,
        dw_creation_disposition: Dword,
        dw_flags_and_attributes: Dword,
        h_template_file: Handle,
    ) -> Handle;
    fn WaitNamedPipeW(lp_named_pipe_name: *const u16, n_time_out: Dword) -> Bool;
    fn WriteFile(
        h_file: Handle,
        lp_buffer: *const u8,
        n_number_of_bytes_to_write: Dword,
        lp_number_of_bytes_written: *mut Dword,
        lp_overlapped: *mut core::ffi::c_void,
    ) -> Bool;
    fn FlushFileBuffers(h_file: Handle) -> Bool;
    fn CloseHandle(h_object: Handle) -> Bool;
    fn GetLastError() -> Dword;
    fn CreateProcessW(
        lp_application_name: *const u16,
        lp_command_line: *mut u16,
        lp_process_attributes: *const core::ffi::c_void,
        lp_thread_attributes: *const core::ffi::c_void,
        b_inherit_handles: Bool,
        dw_creation_flags: Dword,
        lp_environment: *const core::ffi::c_void,
        lp_current_directory: *const u16,
        lp_startup_info: *const StartupInfoW,
        lp_process_information: *mut ProcessInformation,
    ) -> Bool;
    fn WaitForSingleObject(h_handle: Handle, dw_milliseconds: Dword) -> Dword;
    fn GetExitCodeProcess(h_process: Handle, lp_exit_code: *mut Dword) -> Bool;
    fn ExitProcess(u_exit_code: u32) -> !;
}

#[link(name = "user32")]
extern "system" {
    fn AllowSetForegroundWindow(dw_process_id: i32) -> Bool;
}

fn to_wide_null(s: &str) -> Vec<u16> {
    OsStr::new(s).encode_wide().chain(std::iter::once(0)).collect()
}

fn get_self_exe_path() -> Option<PathBuf> {
    let mut buf = vec![0u16; 1024];
    loop {
        let len = unsafe { GetModuleFileNameW(null_mut(), buf.as_mut_ptr(), buf.len() as Dword) } as usize;
        if len == 0 {
            return None;
        }
        if len < buf.len() {
            return Some(PathBuf::from(String::from_utf16_lossy(&buf[..len])));
        }
        if buf.len() >= 32768 {
            return None;
        }
        buf.resize(buf.len() * 2, 0);
    }
}

/// Returns the raw argument tail (including leading whitespace if any) after the executable token.
fn get_raw_arg_tail() -> Vec<u16> {
    unsafe {
        let mut p = GetCommandLineW();
        if p.is_null() {
            return Vec::new();
        }
        while *p == b' ' as u16 || *p == b'\t' as u16 {
            p = p.add(1);
        }
        let mut in_quotes = false;
        while *p != 0 {
            let c = *p;
            if c == b'"' as u16 {
                in_quotes = !in_quotes;
            } else if !in_quotes && (c == b' ' as u16 || c == b'\t' as u16) {
                break;
            }
            p = p.add(1);
        }
        let mut tail = Vec::new();
        while *p != 0 {
            tail.push(*p);
            p = p.add(1);
        }
        tail
    }
}

fn try_send_to_existing_instance(lib_exe: &PathBuf, args: &[String], allow_foreground: bool) -> bool {
    let pipe_name = to_wide_null(r"\\.\pipe\FastExplorer_SingleInstance_Pipe_Global");
    unsafe {
        let mut pipe = CreateFileW(
            pipe_name.as_ptr(),
            GENERIC_WRITE,
            0,
            null(),
            OPEN_EXISTING,
            0,
            null_mut(),
        );

        if pipe == INVALID_HANDLE_VALUE {
            let err = GetLastError();
            if err == ERROR_FILE_NOT_FOUND {
                return false;
            }
            if err == ERROR_PIPE_BUSY && WaitNamedPipeW(pipe_name.as_ptr(), 500) != 0 {
                pipe = CreateFileW(
                    pipe_name.as_ptr(),
                    GENERIC_WRITE,
                    0,
                    null(),
                    OPEN_EXISTING,
                    0,
                    null_mut(),
                );
            }
        }

        if pipe == INVALID_HANDLE_VALUE {
            return false;
        }

        if allow_foreground {
            AllowSetForegroundWindow(ASFW_ANY);
        }

        let mut payload = String::with_capacity(256);
        payload.push_str(&lib_exe.to_string_lossy());
        for arg in args.iter().skip(1) {
            payload.push('\n');
            payload.push_str(arg);
        }
        payload.push('\n');

        let bytes = payload.as_bytes();
        let mut written: Dword = 0;
        let ok = WriteFile(pipe, bytes.as_ptr(), bytes.len() as Dword, &mut written, null_mut()) != 0;
        let _ = FlushFileBuffers(pipe);
        CloseHandle(pipe);
        ok && written == bytes.len() as Dword
    }
}

fn main() {
    let self_exe = match get_self_exe_path() {
        Some(p) => p,
        None => unsafe { ExitProcess(1) },
    };
    let self_dir = match self_exe.parent() {
        Some(d) => d.to_path_buf(),
        None => unsafe { ExitProcess(1) },
    };
    let lib_exe = self_dir.join("lib").join("FastExplorer.exe");
    if !lib_exe.is_file() {
        unsafe { ExitProcess(2) };
    }

    let args: Vec<String> = std::env::args().collect();
    let is_elevated_op = args.len() >= 2 && args[1].eq_ignore_ascii_case("--elevated-op");

    let mut is_exit = false;
    let mut is_background = false;
    for arg in args.iter().skip(1) {
        let clean = arg.trim_matches(|c: char| c == '"' || c == '\'' || c.is_whitespace());
        if clean.eq_ignore_ascii_case("--exit") || clean.eq_ignore_ascii_case("--quit") {
            is_exit = true;
        } else if clean.eq_ignore_ascii_case("--background") || clean.eq_ignore_ascii_case("-b") {
            is_background = true;
        }
    }

    if !is_elevated_op {
        if try_send_to_existing_instance(&lib_exe, &args, !is_exit && !is_background) {
            unsafe { ExitProcess(0) };
        }
        if is_exit {
            unsafe { ExitProcess(0) };
        }
    }

    let app_name = to_wide_null(&lib_exe.to_string_lossy());
    let mut cmd_line = Vec::with_capacity(512);
    cmd_line.push(b'"' as u16);
    cmd_line.extend(OsStr::new(&lib_exe).encode_wide());
    cmd_line.push(b'"' as u16);
    cmd_line.extend(get_raw_arg_tail());
    cmd_line.push(0);

    unsafe {
        let mut si: StartupInfoW = core::mem::zeroed();
        si.cb = core::mem::size_of::<StartupInfoW>() as Dword;
        let mut pi: ProcessInformation = core::mem::zeroed();

        let created = CreateProcessW(
            app_name.as_ptr(),
            cmd_line.as_mut_ptr(),
            null(),
            null(),
            0,
            0,
            null(),
            null(),
            &si,
            &mut pi,
        );

        if created == 0 {
            ExitProcess(GetLastError());
        }

        if !is_background && !is_elevated_op {
            AllowSetForegroundWindow(pi.dw_process_id as i32);
        }

        let mut exit_code: Dword = 0;
        if is_elevated_op {
            WaitForSingleObject(pi.h_process, INFINITE);
            GetExitCodeProcess(pi.h_process, &mut exit_code);
        }

        CloseHandle(pi.h_thread);
        CloseHandle(pi.h_process);
        ExitProcess(exit_code);
    }
}

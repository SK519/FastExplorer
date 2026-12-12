use std::path::Path;
use std::sync::{Arc, OnceLock};

#[cfg(windows)]
use std::path::PathBuf;
#[cfg(windows)]
use std::sync::atomic::{AtomicI32, AtomicU64, Ordering};

static GLOBAL_FS_POOL: OnceLock<Arc<rayon::ThreadPool>> = OnceLock::new();

pub fn global_fs_pool() -> &'static Arc<rayon::ThreadPool> {
    GLOBAL_FS_POOL.get_or_init(|| {
        let threads = std::thread::available_parallelism()
            .map(|n| n.get().clamp(2, 8))
            .unwrap_or(4);
        let pool = rayon::ThreadPoolBuilder::new()
            .num_threads(threads)
            .thread_name(|i| format!("fa-fs-worker-{i}"))
            .build()
            .unwrap_or_else(|_| rayon::ThreadPoolBuilder::new().build().unwrap());
        Arc::new(pool)
    })
}

#[cfg(windows)]
mod win_impl {
    use super::*;
    use std::ffi::OsString;
    use std::os::windows::ffi::{OsStrExt, OsStringExt};
    use windows_sys::Win32::Foundation::{HANDLE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{
        FindClose, FindExInfoBasic, FindExSearchNameMatch, FindFirstFileExW, FindNextFileW,
        FIND_FIRST_EX_LARGE_FETCH, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_HIDDEN,
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_ATTRIBUTE_SYSTEM, WIN32_FIND_DATAW,
    };

    struct FindHandle(HANDLE);

    impl Drop for FindHandle {
        fn drop(&mut self) {
            if self.0 != INVALID_HANDLE_VALUE && self.0 != 0 {
                unsafe {
                    FindClose(self.0);
                }
            }
        }
    }

    #[inline]
    pub fn is_cancelled(cancel_addr: usize) -> bool {
        if cancel_addr != 0 {
            let flag = unsafe { &*(cancel_addr as *const AtomicI32) };
            return flag.load(Ordering::Relaxed) != 0;
        }
        false
    }

    #[inline]
    fn filetime_to_unix_secs(low: u32, high: u32) -> i64 {
        let ft = ((high as u64) << 32) | (low as u64);
        const WINDOWS_TICK_TO_UNIX_EPOCH: u64 = 116_444_736_000_000_000;
        if ft > WINDOWS_TICK_TO_UNIX_EPOCH {
            ((ft - WINDOWS_TICK_TO_UNIX_EPOCH) / 10_000_000) as i64
        } else {
            0
        }
    }

    #[inline]
    fn wide_slice_until_nul(buf: &[u16]) -> &[u16] {
        let len = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        &buf[..len]
    }

    #[inline]
    fn is_dot_or_dotdot(name_w: &[u16]) -> bool {
        (name_w.len() == 1 && name_w[0] == b'.' as u16)
            || (name_w.len() == 2 && name_w[0] == b'.' as u16 && name_w[1] == b'.' as u16)
    }

    #[inline]
    fn should_skip_system_dir_w(name_w: &[u16]) -> bool {
        if name_w.len() == 12 {
            // "$Recycle.Bin"
            const RECYCLE: &[u8] = b"$recycle.bin";
            return name_w
                .iter()
                .zip(RECYCLE.iter())
                .all(|(&w, &b)| w < 128 && (w as u8).to_ascii_lowercase() == b);
        }
        if name_w.len() == 25 {
            // "System Volume Information"
            const SVI: &[u8] = b"system volume information";
            return name_w
                .iter()
                .zip(SVI.iter())
                .all(|(&w, &b)| w < 128 && (w as u8).to_ascii_lowercase() == b);
        }
        false
    }

    fn to_find_pattern_utf16(dir: &Path) -> Vec<u16> {
        let raw = dir.as_os_str();
        let mut wide: Vec<u16> = raw.encode_wide().collect();

        // Use extended-length prefix \\?\ when path approaches MAX_PATH
        if wide.len() >= 230 {
            let has_ext_prefix = wide.len() >= 4
                && wide[0] == b'\\' as u16
                && wide[1] == b'\\' as u16
                && wide[2] == b'?' as u16
                && wide[3] == b'\\' as u16;
            if !has_ext_prefix {
                if wide.len() >= 2 && wide[0] == b'\\' as u16 && wide[1] == b'\\' as u16 {
                    let mut prefixed = Vec::with_capacity(wide.len() + 8);
                    for &b in b"\\\\?\\UNC\\" {
                        prefixed.push(b as u16);
                    }
                    prefixed.extend_from_slice(&wide[2..]);
                    wide = prefixed;
                } else {
                    let mut prefixed = Vec::with_capacity(wide.len() + 6);
                    for &b in b"\\\\?\\" {
                        prefixed.push(b as u16);
                    }
                    prefixed.extend_from_slice(&wide);
                    wide = prefixed;
                }
            }
        }

        if wide.last().copied() != Some(b'\\' as u16) && wide.last().copied() != Some(b'/' as u16) {
            wide.push(b'\\' as u16);
        }
        wide.push(b'*' as u16);
        wide.push(0);
        wide
    }

    pub struct WinWalkEntry {
        pub name: String,
        pub full_path: PathBuf,
        pub is_dir: bool,
        pub size: u64,
        pub mtime_unix: i64,
        pub attrs: u32,
    }

    /// Parallel Win32 `FindFirstFileExW` directory walker with zero extra `symlink_metadata` syscalls.
    pub fn walk_dir_parallel<F>(
        root: &Path,
        min_depth: usize,
        max_depth: Option<usize>,
        show_hidden: bool,
        cancel_addr: usize,
        visitor: &F,
    ) where
        F: Fn(&WinWalkEntry) -> bool + Sync,
    {
        let pool = global_fs_pool();
        pool.install(|| {
            rayon::scope(|s| {
                walk_dir_recursive(
                    s,
                    root.to_path_buf(),
                    1,
                    min_depth,
                    max_depth,
                    show_hidden,
                    cancel_addr,
                    visitor,
                );
            });
        });
    }

    #[allow(clippy::too_many_arguments)]
    fn walk_dir_recursive<'scope, F>(
        scope: &rayon::Scope<'scope>,
        dir: PathBuf,
        depth: usize,
        min_depth: usize,
        max_depth: Option<usize>,
        show_hidden: bool,
        cancel_addr: usize,
        visitor: &'scope F,
    ) where
        F: Fn(&WinWalkEntry) -> bool + Sync,
    {
        if is_cancelled(cancel_addr) {
            return;
        }
        if let Some(md) = max_depth {
            if depth > md {
                return;
            }
        }

        let pattern = to_find_pattern_utf16(&dir);
        let mut data: WIN32_FIND_DATAW = unsafe { std::mem::zeroed() };
        let handle = unsafe {
            FindFirstFileExW(
                pattern.as_ptr(),
                FindExInfoBasic,
                &mut data as *mut WIN32_FIND_DATAW as *mut _,
                FindExSearchNameMatch,
                std::ptr::null(),
                FIND_FIRST_EX_LARGE_FETCH,
            )
        };

        if handle == INVALID_HANDLE_VALUE || handle == 0 {
            return;
        }
        let _guard = FindHandle(handle);

        let can_descend = max_depth.map_or(true, |md| depth < md);
        let mut subdirs: Vec<PathBuf> = Vec::new();
        let emit_here = depth >= min_depth;

        loop {
            if is_cancelled(cancel_addr) {
                return;
            }

            let name_w = wide_slice_until_nul(&data.cFileName);
            if !name_w.is_empty() && !is_dot_or_dotdot(name_w) {
                let attrs = data.dwFileAttributes;
                let hidden_or_sys = (attrs & (FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM)) != 0;
                if show_hidden || !hidden_or_sys {
                    let is_dir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                    let is_reparse = (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                    let skip_sys_dir = is_dir && should_skip_system_dir_w(name_w);

                    if !skip_sys_dir {
                        let name_os = OsString::from_wide(name_w);
                        let full_path = dir.join(&name_os);

                        if emit_here {
                            let name = name_os.to_string_lossy().into_owned();
                            let size = if is_dir {
                                0
                            } else {
                                ((data.nFileSizeHigh as u64) << 32) | (data.nFileSizeLow as u64)
                            };
                            let mtime_unix = filetime_to_unix_secs(
                                data.ftLastWriteTime.dwLowDateTime,
                                data.ftLastWriteTime.dwHighDateTime,
                            );
                            let entry = WinWalkEntry {
                                name,
                                full_path: full_path.clone(),
                                is_dir,
                                size,
                                mtime_unix,
                                attrs,
                            };
                            if !visitor(&entry) {
                                return;
                            }
                        }

                        if is_dir && !is_reparse && can_descend {
                            subdirs.push(full_path);
                        }
                    }
                }
            }

            let ok = unsafe { FindNextFileW(handle, &mut data) };
            if ok == 0 {
                break;
            }
        }

        drop(_guard);

        if let Some((first, rest)) = subdirs.split_first() {
            for sub in rest {
                if is_cancelled(cancel_addr) {
                    return;
                }
                let sub_buf = sub.clone();
                scope.spawn(move |s| {
                    walk_dir_recursive(
                        s,
                        sub_buf,
                        depth + 1,
                        min_depth,
                        max_depth,
                        show_hidden,
                        cancel_addr,
                        visitor,
                    );
                });
            }
            walk_dir_recursive(
                scope,
                first.clone(),
                depth + 1,
                min_depth,
                max_depth,
                show_hidden,
                cancel_addr,
                visitor,
            );
        }
    }

    /// Parallel Win32 `FindFirstFileExW` folder size & item count aggregation.
    pub fn calc_dir_size_parallel<R>(
        root: &Path,
        cancel_addr: usize,
        total_bytes: &AtomicU64,
        total_files: &AtomicU64,
        total_folders: &AtomicU64,
        report: &R,
    ) -> bool
    where
        R: Fn() -> bool + Sync,
    {
        let pool = global_fs_pool();
        let cancelled = std::sync::atomic::AtomicBool::new(false);
        pool.install(|| {
            rayon::scope(|s| {
                calc_dir_size_recursive(
                    s,
                    root.to_path_buf(),
                    cancel_addr,
                    total_bytes,
                    total_files,
                    total_folders,
                    &cancelled,
                    report,
                );
            });
        });
        !cancelled.load(Ordering::Relaxed) && !is_cancelled(cancel_addr)
    }

    #[allow(clippy::too_many_arguments)]
    fn calc_dir_size_recursive<'scope, R>(
        scope: &rayon::Scope<'scope>,
        dir: PathBuf,
        cancel_addr: usize,
        total_bytes: &'scope AtomicU64,
        total_files: &'scope AtomicU64,
        total_folders: &'scope AtomicU64,
        cancelled: &'scope std::sync::atomic::AtomicBool,
        report: &'scope R,
    ) where
        R: Fn() -> bool + Sync,
    {
        if cancelled.load(Ordering::Relaxed) || is_cancelled(cancel_addr) {
            return;
        }

        let pattern = to_find_pattern_utf16(&dir);
        let mut data: WIN32_FIND_DATAW = unsafe { std::mem::zeroed() };
        let handle = unsafe {
            FindFirstFileExW(
                pattern.as_ptr(),
                FindExInfoBasic,
                &mut data as *mut WIN32_FIND_DATAW as *mut _,
                FindExSearchNameMatch,
                std::ptr::null(),
                FIND_FIRST_EX_LARGE_FETCH,
            )
        };

        if handle == INVALID_HANDLE_VALUE || handle == 0 {
            return;
        }
        let _guard = FindHandle(handle);

        let mut local_bytes: u64 = 0;
        let mut local_files: u64 = 0;
        let mut local_folders: u64 = 0;
        let mut subdirs: Vec<PathBuf> = Vec::new();

        loop {
            if cancelled.load(Ordering::Relaxed) || is_cancelled(cancel_addr) {
                break;
            }

            let name_w = wide_slice_until_nul(&data.cFileName);
            if !name_w.is_empty() && !is_dot_or_dotdot(name_w) {
                let attrs = data.dwFileAttributes;
                let is_dir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                let is_reparse = (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;

                if is_dir {
                    local_folders += 1;
                    if !is_reparse {
                        subdirs.push(dir.join(OsString::from_wide(name_w)));
                    }
                } else {
                    local_bytes +=
                        ((data.nFileSizeHigh as u64) << 32) | (data.nFileSizeLow as u64);
                    local_files += 1;
                }
            }

            let ok = unsafe { FindNextFileW(handle, &mut data) };
            if ok == 0 {
                break;
            }
        }

        drop(_guard);

        if local_bytes > 0 {
            total_bytes.fetch_add(local_bytes, Ordering::Relaxed);
        }
        if local_files > 0 {
            total_files.fetch_add(local_files, Ordering::Relaxed);
        }
        if local_folders > 0 {
            total_folders.fetch_add(local_folders, Ordering::Relaxed);
        }

        if report() {
            cancelled.store(true, Ordering::Relaxed);
            return;
        }

        if let Some((first, rest)) = subdirs.split_first() {
            for sub in rest {
                if cancelled.load(Ordering::Relaxed) || is_cancelled(cancel_addr) {
                    return;
                }
                let sub_buf = sub.clone();
                scope.spawn(move |s| {
                    calc_dir_size_recursive(
                        s,
                        sub_buf,
                        cancel_addr,
                        total_bytes,
                        total_files,
                        total_folders,
                        cancelled,
                        report,
                    );
                });
            }
            calc_dir_size_recursive(
                scope,
                first.clone(),
                cancel_addr,
                total_bytes,
                total_files,
                total_folders,
                cancelled,
                report,
            );
        }
    }
}

#[cfg(windows)]
pub use win_impl::{calc_dir_size_parallel, walk_dir_parallel};

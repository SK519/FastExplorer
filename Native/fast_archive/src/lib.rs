mod common;
mod compress;
mod extract;
mod extract_single;
mod fs_ops;
mod hash;
mod list;
mod thumb;
mod win_walk;

use common::{
    write_out_string, FaProgressCallback, ProgressContext, FA_ERR_INVALID_ARG, FA_ERR_PANIC, FA_OK,
};
use fs_ops::{FaFolderSizeCallback, FaSearchBatchCallback, FaSearchBinaryBatchCallback};
use std::ffi::{c_char, c_void, CStr, CString};
use std::panic::catch_unwind;
use std::path::Path;
use std::sync::atomic::AtomicI32;

const ENGINE_VERSION: u32 = 5;

unsafe fn read_c_str(ptr: *const c_char) -> Result<String, i32> {
    if ptr.is_null() {
        return Err(FA_ERR_INVALID_ARG);
    }
    CStr::from_ptr(ptr)
        .to_str()
        .map(|s| s.to_string())
        .map_err(|_| FA_ERR_INVALID_ARG)
}

#[no_mangle]
pub extern "C" fn fa_version() -> u32 {
    ENGINE_VERSION
}

#[no_mangle]
pub unsafe extern "C" fn fa_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        let _ = CString::from_raw(ptr);
    }
}

#[no_mangle]
pub unsafe extern "C" fn fa_free_buffer(ptr: *mut u8, len: usize) {
    if !ptr.is_null() && len > 0 {
        let _ = Box::from_raw(std::ptr::slice_from_raw_parts_mut(ptr, len));
    }
}

fn clamp_utf8_len(s: &str, max_bytes: usize) -> usize {
    if s.len() <= max_bytes {
        return s.len();
    }
    let mut end = max_bytes;
    while end > 0 && !s.is_char_boundary(end) {
        end -= 1;
    }
    end
}

pub(crate) fn encode_archive_entries_bin(entries: &[common::ArchiveEntryDto]) -> Vec<u8> {
    let mut out = Vec::with_capacity(4 + entries.len() * 48);
    out.extend_from_slice(&(entries.len() as u32).to_le_bytes());
    for e in entries {
        out.push(if e.d { 1 } else { 0 });
        out.extend_from_slice(&e.s.to_le_bytes());
        out.extend_from_slice(&e.m.to_le_bytes());
        let k_len = clamp_utf8_len(&e.k, u16::MAX as usize);
        out.extend_from_slice(&(k_len as u16).to_le_bytes());
        out.extend_from_slice(&e.k.as_bytes()[..k_len]);
    }
    out
}

#[no_mangle]
pub unsafe extern "C" fn fa_list_entries_bin(
    archive_path: *const c_char,
    out_data: *mut *mut u8,
    out_len: *mut usize,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if out_data.is_null() || out_len.is_null() {
            return FA_ERR_INVALID_ARG;
        }
        *out_data = std::ptr::null_mut();
        *out_len = 0;
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }

        let path_str = match read_c_str(archive_path) {
            Ok(s) => s,
            Err(code) => return code,
        };

        match list::list_archive_entries(Path::new(&path_str)) {
            Ok(entries) => {
                let buf = encode_archive_entries_bin(&entries);
                let len = buf.len();
                let raw = Box::into_raw(buf.into_boxed_slice()) as *mut u8;
                *out_data = raw;
                *out_len = len;
                FA_OK
            }
            Err(e) => {
                write_out_string(out_error, &e);
                common::FA_ERR_FORMAT
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_list_entries(
    archive_path: *const c_char,
    out_json: *mut *mut c_char,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if out_json.is_null() {
            return FA_ERR_INVALID_ARG;
        }
        *out_json = std::ptr::null_mut();
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }

        let path_str = match read_c_str(archive_path) {
            Ok(s) => s,
            Err(code) => return code,
        };

        match list::list_archive_entries(Path::new(&path_str)) {
            Ok(entries) => match serde_json::to_string(&entries) {
                Ok(json) => {
                    write_out_string(out_json, &json);
                    FA_OK
                }
                Err(e) => {
                    write_out_string(out_error, &e.to_string());
                    common::FA_ERR_FORMAT
                }
            },
            Err(e) => {
                write_out_string(out_error, &e);
                common::FA_ERR_FORMAT
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_extract_all(
    archive_path: *const c_char,
    dest_dir: *const c_char,
    progress_cb: Option<FaProgressCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
    pause_flag: *const AtomicI32,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let archive_str = match read_c_str(archive_path) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let dest_str = match read_c_str(dest_dir) {
            Ok(s) => s,
            Err(c) => return c,
        };

        let ctx = ProgressContext::new(progress_cb, user_data, cancel_flag, pause_flag);
        match extract::extract_all(Path::new(&archive_str), Path::new(&dest_str), &ctx) {
            Ok(()) => FA_OK,
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_extract_entry(
    archive_path: *const c_char,
    entry_key: *const c_char,
    dest_file: *const c_char,
    max_bytes: u64,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let archive_str = match read_c_str(archive_path) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let key_str = match read_c_str(entry_key) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let dest_str = match read_c_str(dest_file) {
            Ok(s) => s,
            Err(c) => return c,
        };

        match extract::extract_single_entry(
            Path::new(&archive_str),
            &key_str,
            Path::new(&dest_str),
            max_bytes,
        ) {
            Ok(()) => FA_OK,
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_compress_zip(
    paths_json: *const c_char,
    dest_zip: *const c_char,
    level: i32,
    progress_cb: Option<FaProgressCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
    pause_flag: *const AtomicI32,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let json_str = match read_c_str(paths_json) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let dest_str = match read_c_str(dest_zip) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let paths: Vec<String> = match serde_json::from_str(&json_str) {
            Ok(p) => p,
            Err(e) => {
                write_out_string(out_error, &e.to_string());
                return FA_ERR_INVALID_ARG;
            }
        };

        let ctx = ProgressContext::new(progress_cb, user_data, cancel_flag, pause_flag);
        match compress::compress_zip(&paths, Path::new(&dest_str), level, &ctx) {
            Ok(()) => FA_OK,
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_compress_7z(
    paths_json: *const c_char,
    dest_7z: *const c_char,
    level: i32,
    progress_cb: Option<FaProgressCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
    pause_flag: *const AtomicI32,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let json_str = match read_c_str(paths_json) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let dest_str = match read_c_str(dest_7z) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let paths: Vec<String> = match serde_json::from_str(&json_str) {
            Ok(p) => p,
            Err(e) => {
                write_out_string(out_error, &e.to_string());
                return FA_ERR_INVALID_ARG;
            }
        };

        let ctx = ProgressContext::new(progress_cb, user_data, cancel_flag, pause_flag);
        match compress::compress_7z(&paths, Path::new(&dest_str), level, &ctx) {
            Ok(()) => FA_OK,
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_compress_tar(
    paths_json: *const c_char,
    dest_tar: *const c_char,
    gzip_level: i32,
    progress_cb: Option<FaProgressCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
    pause_flag: *const AtomicI32,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let json_str = match read_c_str(paths_json) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let dest_str = match read_c_str(dest_tar) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let paths: Vec<String> = match serde_json::from_str(&json_str) {
            Ok(p) => p,
            Err(e) => {
                write_out_string(out_error, &e.to_string());
                return FA_ERR_INVALID_ARG;
            }
        };

        let ctx = ProgressContext::new(progress_cb, user_data, cancel_flag, pause_flag);
        match compress::compress_tar(&paths, Path::new(&dest_str), gzip_level, &ctx) {
            Ok(()) => FA_OK,
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_calc_folder_size(
    paths_json: *const c_char,
    progress_cb: Option<FaFolderSizeCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
    out_total_bytes: *mut u64,
    out_total_files: *mut u64,
    out_total_folders: *mut u64,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let json_str = match read_c_str(paths_json) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let paths: Vec<String> = match serde_json::from_str(&json_str) {
            Ok(p) => p,
            Err(e) => {
                write_out_string(out_error, &e.to_string());
                return FA_ERR_INVALID_ARG;
            }
        };

        match fs_ops::calc_folder_size_with_partial(&paths, progress_cb, user_data, cancel_flag) {
            Ok((bytes, files, folders)) => {
                if !out_total_bytes.is_null() {
                    *out_total_bytes = bytes;
                }
                if !out_total_files.is_null() {
                    *out_total_files = files;
                }
                if !out_total_folders.is_null() {
                    *out_total_folders = folders;
                }
                FA_OK
            }
            Err((code, msg, partial_bytes, partial_files, partial_folders)) => {
                if !out_total_bytes.is_null() {
                    *out_total_bytes = partial_bytes;
                }
                if !out_total_files.is_null() {
                    *out_total_files = partial_files;
                }
                if !out_total_folders.is_null() {
                    *out_total_folders = partial_folders;
                }
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_search_subfolders(
    root_path: *const c_char,
    keyword: *const c_char,
    show_hidden: i32,
    skip_root_direct: i32,
    batch_cb: Option<FaSearchBatchCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let Some(cb) = batch_cb else {
            return FA_ERR_INVALID_ARG;
        };
        let root_str = match read_c_str(root_path) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let kw_str = match read_c_str(keyword) {
            Ok(s) => s,
            Err(c) => return c,
        };

        match fs_ops::search_subfolders(
            Path::new(&root_str),
            &kw_str,
            show_hidden != 0,
            skip_root_direct != 0,
            cb,
            user_data,
            cancel_flag,
        ) {
            Ok(()) => FA_OK,
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_search_advanced(
    options_json: *const c_char,
    batch_cb: Option<FaSearchBatchCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let Some(cb) = batch_cb else {
            return FA_ERR_INVALID_ARG;
        };
        let json_str = match read_c_str(options_json) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let opts: fs_ops::SearchOptionsDto = match serde_json::from_str(&json_str) {
            Ok(o) => o,
            Err(e) => {
                write_out_string(out_error, &e.to_string());
                return FA_ERR_INVALID_ARG;
            }
        };

        match fs_ops::search_advanced(&opts, cb, user_data, cancel_flag) {
            Ok(()) => FA_OK,
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_search_advanced_bin(
    options_json: *const c_char,
    batch_cb: Option<FaSearchBinaryBatchCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }
        let Some(cb) = batch_cb else {
            return FA_ERR_INVALID_ARG;
        };
        let json_str = match read_c_str(options_json) {
            Ok(s) => s,
            Err(c) => return c,
        };
        let opts: fs_ops::SearchOptionsDto = match serde_json::from_str(&json_str) {
            Ok(o) => o,
            Err(e) => {
                write_out_string(out_error, &e.to_string());
                return FA_ERR_INVALID_ARG;
            }
        };

        match fs_ops::search_advanced_bin(&opts, cb, user_data, cancel_flag) {
            Ok(()) => FA_OK,
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_decode_thumbnail(
    file_path: *const c_char,
    max_size: u32,
    out_data: *mut *mut u8,
    out_len: *mut usize,
    out_width: *mut u32,
    out_height: *mut u32,
    out_orig_width: *mut u32,
    out_orig_height: *mut u32,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if out_data.is_null() || out_len.is_null() {
            return FA_ERR_INVALID_ARG;
        }
        *out_data = std::ptr::null_mut();
        *out_len = 0;
        if !out_width.is_null() {
            *out_width = 0;
        }
        if !out_height.is_null() {
            *out_height = 0;
        }
        if !out_orig_width.is_null() {
            *out_orig_width = 0;
        }
        if !out_orig_height.is_null() {
            *out_orig_height = 0;
        }
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }

        let path_str = match read_c_str(file_path) {
            Ok(s) => s,
            Err(c) => return c,
        };

        match thumb::decode_thumbnail_bgra8(Path::new(&path_str), max_size) {
            Ok(decoded) => {
                let len = decoded.pixels.len();
                let raw = Box::into_raw(decoded.pixels.into_boxed_slice()) as *mut u8;
                *out_data = raw;
                *out_len = len;
                if !out_width.is_null() {
                    *out_width = decoded.width;
                }
                if !out_height.is_null() {
                    *out_height = decoded.height;
                }
                if !out_orig_width.is_null() {
                    *out_orig_width = decoded.orig_width;
                }
                if !out_orig_height.is_null() {
                    *out_orig_height = decoded.orig_height;
                }
                FA_OK
            }
            Err(e) => {
                write_out_string(out_error, &e);
                common::FA_ERR_FORMAT
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[no_mangle]
pub unsafe extern "C" fn fa_hash_file(
    file_path: *const c_char,
    cancel_flag: *const AtomicI32,
    out_sha256_hex: *mut *mut c_char,
    out_md5_hex: *mut *mut c_char,
    out_error: *mut *mut c_char,
) -> i32 {
    let res = catch_unwind(|| {
        if !out_sha256_hex.is_null() {
            *out_sha256_hex = std::ptr::null_mut();
        }
        if !out_md5_hex.is_null() {
            *out_md5_hex = std::ptr::null_mut();
        }
        if !out_error.is_null() {
            *out_error = std::ptr::null_mut();
        }

        let path_str = match read_c_str(file_path) {
            Ok(s) => s,
            Err(c) => return c,
        };

        match hash::hash_file_parallel(Path::new(&path_str), cancel_flag) {
            Ok((sha, md5)) => {
                write_out_string(out_sha256_hex, &sha);
                write_out_string(out_md5_hex, &md5);
                FA_OK
            }
            Err((code, msg)) => {
                write_out_string(out_error, &msg);
                code
            }
        }
    });

    res.unwrap_or(FA_ERR_PANIC)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn make_temp_dir(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir()
            .join("fast_archive_tests")
            .join(format!("{}_{}", name, std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn roundtrip_zip_7z_tar_targz_and_security() {
        let root = make_temp_dir("roundtrip");
        let src_dir = root.join("sample_folder");
        fs::create_dir_all(src_dir.join("sub")).unwrap();

        let payload_a = "Hello FastExplorer Rust Engine!\n".repeat(2000);
        let payload_b: Vec<u8> = (0..50_000).map(|i| (i % 251) as u8).collect();
        fs::write(src_dir.join("hello.txt"), &payload_a).unwrap();
        fs::write(src_dir.join("sub").join("data.bin"), &payload_b).unwrap();

        let input_paths = vec![src_dir.to_string_lossy().to_string()];
        let ctx = ProgressContext::new(None, std::ptr::null_mut(), std::ptr::null(), std::ptr::null());

        // 1. ZIP
        let zip_path = root.join("test.zip");
        compress::compress_zip(&input_paths, &zip_path, 2, &ctx).expect("zip compress");
        let zip_entries = list::list_archive_entries(&zip_path).expect("zip list");
        assert!(zip_entries.iter().any(|e| e.k == "sample_folder/hello.txt"));
        assert!(zip_entries.iter().any(|e| e.k == "sample_folder/sub/data.bin"));

        let zip_out = root.join("out_zip");
        extract::extract_all(&zip_path, &zip_out, &ctx).expect("zip extract");
        assert_eq!(
            fs::read_to_string(zip_out.join("sample_folder/hello.txt")).unwrap(),
            payload_a
        );
        assert_eq!(
            fs::read(zip_out.join("sample_folder/sub/data.bin")).unwrap(),
            payload_b
        );

        // Single entry extraction + size limit check
        let single_out = root.join("single_hello.txt");
        extract::extract_single_entry(&zip_path, "sample_folder/hello.txt", &single_out, 10 * 1024 * 1024)
            .expect("single extract");
        assert_eq!(fs::read_to_string(&single_out).unwrap(), payload_a);

        let limit_err = extract::extract_single_entry(&zip_path, "sample_folder/hello.txt", &root.join("too_big.txt"), 100);
        assert!(matches!(limit_err, Err((common::FA_ERR_SIZE_LIMIT, _))));

        // 2. 7z (LZMA2)
        let sz_path = root.join("test.7z");
        compress::compress_7z(&input_paths, &sz_path, 2, &ctx).expect("7z compress");
        let sz_entries = list::list_archive_entries(&sz_path).expect("7z list");
        assert!(sz_entries.iter().any(|e| e.k == "sample_folder/hello.txt"));

        let sz_out = root.join("out_7z");
        extract::extract_all(&sz_path, &sz_out, &ctx).expect("7z extract");
        assert_eq!(
            fs::read_to_string(sz_out.join("sample_folder/hello.txt")).unwrap(),
            payload_a
        );
        assert_eq!(
            fs::read(sz_out.join("sample_folder/sub/data.bin")).unwrap(),
            payload_b
        );

        // 3. TAR & TAR.GZ
        let tar_path = root.join("test.tar");
        compress::compress_tar(&input_paths, &tar_path, -1, &ctx).expect("tar compress");
        let tgz_path = root.join("test.tar.gz");
        compress::compress_tar(&input_paths, &tgz_path, 2, &ctx).expect("targz compress");

        let tgz_entries = list::list_archive_entries(&tgz_path).expect("targz list");
        assert!(tgz_entries.iter().any(|e| e.k == "sample_folder/hello.txt"));

        let tgz_out = root.join("out_tgz");
        extract::extract_all(&tgz_path, &tgz_out, &ctx).expect("targz extract");
        assert_eq!(
            fs::read_to_string(tgz_out.join("sample_folder/hello.txt")).unwrap(),
            payload_a
        );

        // 4. Zip Slip sanitization
        assert!(common::safe_join_dest(&root, "../evil.txt").is_none());
        assert!(common::safe_join_dest(&root, "C:\\Windows\\system32\\cmd.exe").is_none());
        assert!(common::safe_join_dest(&root, "a/b/../../c").is_none());

        // 5. Parallel folder size calculation
        let (bytes, files, folders) =
            fs_ops::calc_folder_size(&input_paths, None, std::ptr::null_mut(), std::ptr::null())
                .expect("calc folder size");
        assert_eq!(files, 2);
        assert!(folders >= 2);
        assert_eq!(bytes, (payload_a.len() + payload_b.len()) as u64);

        // 6. Parallel subfolder search
        extern "C" fn collect_cb(json_ptr: *const c_char, ud: *mut c_void) -> i32 {
            let s = unsafe { CStr::from_ptr(json_ptr).to_str().unwrap().to_string() };
            let vec = unsafe { &mut *(ud as *mut Vec<String>) };
            vec.push(s);
            0
        }
        let mut batches: Vec<String> = Vec::new();
        fs_ops::search_subfolders(
            &root,
            "data.bin",
            true,
            true,
            collect_cb,
            (&mut batches as *mut Vec<String>) as *mut c_void,
            std::ptr::null(),
        )
        .expect("search subfolders");
        let combined = batches.join("");
        assert!(combined.contains("data.bin"));
        assert!(!combined.contains("hello.txt"));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn parallel_zip_and_multimember_targz_and_cancel() {
        let root = make_temp_dir("parallel_compress");
        let src_dir = root.join("batch");
        fs::create_dir_all(src_dir.join("nested")).unwrap();
        fs::create_dir_all(src_dir.join("empty_sub")).unwrap();

        // Create 20 compressible files + 2 precompressed dummy files
        let text_payload = "FastExplorer parallel compression benchmark payload.\n".repeat(400);
        for i in 0..20 {
            fs::write(src_dir.join(format!("doc_{i:02}.txt")), &text_payload).unwrap();
        }
        let png_dummy: Vec<u8> = (0..16_384).map(|i| ((i * 31) % 256) as u8).collect();
        fs::write(src_dir.join("nested").join("photo.png"), &png_dummy).unwrap();

        // >2MB payload to trigger ParallelGzipWriter multi-member path
        let big_payload = "0123456789ABCDEF".repeat(160_000); // ~2.56 MB
        fs::write(src_dir.join("nested").join("big.log"), &big_payload).unwrap();

        let input_paths = vec![src_dir.to_string_lossy().to_string()];
        let ctx = ProgressContext::new(None, std::ptr::null_mut(), std::ptr::null(), std::ptr::null());

        // 1. Parallel ZIP + Smart Store + empty dir
        let zip_path = root.join("parallel.zip");
        compress::compress_zip(&input_paths, &zip_path, 2, &ctx).expect("parallel zip");
        let zip_entries = list::list_archive_entries(&zip_path).expect("list parallel zip");
        assert!(zip_entries.iter().any(|e| e.k == "batch/doc_00.txt"));
        assert!(zip_entries.iter().any(|e| e.k == "batch/doc_19.txt"));
        assert!(zip_entries.iter().any(|e| e.k == "batch/nested/photo.png"));
        assert!(zip_entries.iter().any(|e| e.k == "batch/nested/big.log"));

        let zip_out = root.join("out_zip");
        extract::extract_all(&zip_path, &zip_out, &ctx).expect("extract parallel zip");
        assert_eq!(
            fs::read_to_string(zip_out.join("batch/doc_07.txt")).unwrap(),
            text_payload
        );
        assert_eq!(
            fs::read(zip_out.join("batch/nested/photo.png")).unwrap(),
            png_dummy
        );
        assert_eq!(
            fs::read_to_string(zip_out.join("batch/nested/big.log")).unwrap(),
            big_payload
        );
        assert!(zip_out.join("batch/empty_sub").is_dir());

        // 2. Multi-member Parallel TAR.GZ (>2MB)
        let tgz_path = root.join("parallel.tar.gz");
        compress::compress_tar(&input_paths, &tgz_path, 2, &ctx).expect("parallel targz");
        let tgz_out = root.join("out_tgz");
        extract::extract_all(&tgz_path, &tgz_out, &ctx).expect("extract parallel targz");
        assert_eq!(
            fs::read_to_string(tgz_out.join("batch/nested/big.log")).unwrap(),
            big_payload
        );
        assert_eq!(
            fs::read(tgz_out.join("batch/nested/photo.png")).unwrap(),
            png_dummy
        );

        // 3. Cancellation check
        let cancel = AtomicI32::new(1);
        let cancel_ctx = ProgressContext::new(None, std::ptr::null_mut(), &cancel, std::ptr::null());
        let cancel_zip = root.join("cancelled.zip");
        let res = compress::compress_zip(&input_paths, &cancel_zip, 2, &cancel_ctx);
        assert!(matches!(res, Err((common::FA_ERR_CANCELLED, _))));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn binary_encoding_roundtrip_and_partial_cancel() {
        // 1. Archive entries binary encoding
        let entries = vec![
            common::ArchiveEntryDto {
                k: "dir/file.txt".to_string(),
                s: 12345,
                d: false,
                m: 1_700_000_000,
            },
            common::ArchiveEntryDto {
                k: "dir".to_string(),
                s: 0,
                d: true,
                m: 0,
            },
        ];
        let bin = encode_archive_entries_bin(&entries);
        assert_eq!(u32::from_le_bytes(bin[0..4].try_into().unwrap()), 2);
        assert_eq!(bin[4], 0); // is_dir = false
        assert_eq!(u64::from_le_bytes(bin[5..13].try_into().unwrap()), 12345);
        assert_eq!(i64::from_le_bytes(bin[13..21].try_into().unwrap()), 1_700_000_000);
        let k_len = u16::from_le_bytes(bin[21..23].try_into().unwrap()) as usize;
        assert_eq!(&bin[23..23 + k_len], b"dir/file.txt");

        // 2. Search hits binary encoding + fa_search_advanced_bin
        let root = make_temp_dir("bin_search");
        fs::create_dir_all(root.join("sub")).unwrap();
        fs::write(root.join("sub").join("日本語.txt"), "hello rust simd").unwrap();

        extern "C" fn collect_bin(ptr: *const u8, len: usize, ud: *mut c_void) -> i32 {
            let slice = unsafe { std::slice::from_raw_parts(ptr, len) };
            let out = unsafe { &mut *(ud as *mut Vec<u8>) };
            out.extend_from_slice(slice);
            0
        }

        let opts = fs_ops::SearchOptionsDto {
            roots: vec![root.to_string_lossy().to_string()],
            query: "simd".to_string(),
            show_hidden: true,
            include_subfolders: true,
            skip_root_direct: false,
            case_sensitive: false,
            search_content: true,
            max_content_bytes: 1024 * 1024,
            kind_filter: None,
            date_filter: None,
            size_filter: None,
        };
        let mut collected = Vec::new();
        fs_ops::search_advanced_bin(
            &opts,
            collect_bin,
            (&mut collected as *mut Vec<u8>) as *mut c_void,
            std::ptr::null(),
        )
        .expect("binary search");

        assert!(collected.len() > 4);
        assert_eq!(u32::from_le_bytes(collected[0..4].try_into().unwrap()), 1);
        let n_len = u16::from_le_bytes(collected[25..27].try_into().unwrap()) as usize;
        let name = std::str::from_utf8(&collected[27..27 + n_len]).unwrap();
        assert_eq!(name, "日本語.txt");

        // 3. Cancellation returns FA_ERR_CANCELLED with partial counts
        let cancel = AtomicI32::new(1);
        let res = fs_ops::calc_folder_size_with_partial(
            &[root.to_string_lossy().to_string()],
            None,
            std::ptr::null_mut(),
            &cancel,
        );
        assert!(matches!(res, Err((common::FA_ERR_CANCELLED, _, _, _, _))));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn hash_vectors_parallel_and_cancel() {
        fn md5_hex(input: &[u8]) -> String {
            let mut h = hash::Md5Hasher::new();
            h.update(input);
            hash::to_lower_hex(&h.finalize())
        }

        // RFC 1321 MD5 test vectors
        assert_eq!(md5_hex(b""), "d41d8cd98f00b204e9800998ecf8427e");
        assert_eq!(md5_hex(b"abc"), "900150983cd24fb0d6963f7d28e17f72");
        assert_eq!(
            md5_hex(b"message digest"),
            "f96b697d7cb7938d525a2f31aaf161d0"
        );
        assert_eq!(
            md5_hex(b"abcdefghijklmnopqrstuvwxyz"),
            "c3fcd3d76192e4007dfb496cca67e13b"
        );

        let root = make_temp_dir("hash_test");
        let abc_path = root.join("abc.txt");
        fs::write(&abc_path, b"abc").unwrap();
        let (sha_abc, md5_abc) = hash::hash_file_parallel(&abc_path, std::ptr::null()).unwrap();
        assert_eq!(
            sha_abc,
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
        assert_eq!(md5_abc, "900150983cd24fb0d6963f7d28e17f72");

        // > 128 KB payload to exercise rayon::join parallel hashing
        let big_data: Vec<u8> = (0..200_000).map(|i| (i % 251) as u8).collect();
        let big_path = root.join("big.bin");
        fs::write(&big_path, &big_data).unwrap();
        let (sha_big, md5_big) = hash::hash_file_parallel(&big_path, std::ptr::null()).unwrap();
        assert_eq!(sha_big.len(), 64);
        assert_eq!(md5_big, md5_hex(&big_data));

        // Cancellation
        let cancel = AtomicI32::new(1);
        let cancel_res = hash::hash_file_parallel(&big_path, &cancel);
        assert!(matches!(cancel_res, Err((common::FA_ERR_CANCELLED, _))));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn thumbnail_decode_bgra8_and_premultiply() {
        let root = make_temp_dir("thumb_test");
        let png_path = root.join("sample.png");

        // 200x100 RGBA image: top half opaque red (255,0,0,255), bottom half semi-transparent blue (0,0,255,128)
        let mut img = image::RgbaImage::new(200, 100);
        for y in 0..100 {
            for x in 0..200 {
                let px = if y < 50 {
                    image::Rgba([255, 0, 0, 255])
                } else {
                    image::Rgba([0, 0, 255, 128])
                };
                img.put_pixel(x, y, px);
            }
        }
        img.save(&png_path).unwrap();

        let decoded = thumb::decode_thumbnail_bgra8(&png_path, 64).expect("decode thumb");
        assert_eq!(decoded.orig_width, 200);
        assert_eq!(decoded.orig_height, 100);
        assert_eq!(decoded.width, 64);
        assert_eq!(decoded.height, 32);
        assert_eq!(decoded.pixels.len(), 64 * 32 * 4);

        // Top-left pixel should be opaque red in BGRA8: (B=0, G=0, R=255, A=255)
        assert_eq!(&decoded.pixels[0..4], &[0, 0, 255, 255]);

        // Bottom-left pixel should be premultiplied blue in BGRA8: B ~ 128, G=0, R=0, A=128
        let bot_idx = (31 * 64) * 4;
        assert!(decoded.pixels[bot_idx] >= 125 && decoded.pixels[bot_idx] <= 130);
        assert_eq!(decoded.pixels[bot_idx + 1], 0);
        assert_eq!(decoded.pixels[bot_idx + 2], 0);
        assert_eq!(decoded.pixels[bot_idx + 3], 128);

        let _ = fs::remove_dir_all(&root);
    }
}

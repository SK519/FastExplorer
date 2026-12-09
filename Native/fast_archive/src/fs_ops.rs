use crate::common::{FA_ERR_CANCELLED, FA_ERR_IO, FA_OK};
use serde::{Deserialize, Serialize};
use std::ffi::{c_char, c_void, CString};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicI32, AtomicU64, Ordering};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

#[cfg(windows)]
use std::os::windows::fs::MetadataExt;

const FILE_ATTRIBUTE_HIDDEN: u32 = 0x0002;
const FILE_ATTRIBUTE_SYSTEM: u32 = 0x0004;
const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0400;

/// Progress callback for parallel folder size calculation.
/// Return non-zero to cancel.
pub type FaFolderSizeCallback = extern "C" fn(
    total_bytes: u64,
    total_files: u64,
    total_folders: u64,
    user_data: *mut c_void,
) -> i32;

/// Batch streaming callback for parallel subfolder search.
/// Return non-zero to cancel.
pub type FaSearchBatchCallback =
    extern "C" fn(batch_json_utf8: *const c_char, user_data: *mut c_void) -> i32;

#[derive(Serialize)]
pub struct SearchHitDto {
    /// File or directory name.
    pub n: String,
    /// Full path.
    pub p: String,
    /// True if directory.
    pub d: bool,
    /// File size in bytes (0 for directories).
    pub s: u64,
    /// Last modified Unix timestamp (seconds).
    pub m: i64,
    /// Raw Windows file attributes.
    pub a: u32,
}

#[inline]
fn is_cancelled(cancel_flag: usize) -> bool {
    if cancel_flag != 0 {
        let flag = unsafe { &*(cancel_flag as *const AtomicI32) };
        return flag.load(Ordering::Relaxed) != 0;
    }
    false
}

#[inline]
fn metadata_attributes(meta: &std::fs::Metadata) -> u32 {
    #[cfg(windows)]
    {
        meta.file_attributes()
    }
    #[cfg(not(windows))]
    {
        let _ = meta;
        0
    }
}

#[inline]
fn metadata_mtime_secs(meta: &std::fs::Metadata) -> i64 {
    meta.modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

#[inline]
fn is_reparse_or_symlink(meta: &std::fs::Metadata) -> bool {
    if meta.file_type().is_symlink() {
        return true;
    }
    (metadata_attributes(meta) & FILE_ATTRIBUTE_REPARSE_POINT) != 0
}

/// Parallel folder size & item count calculation across one or more paths.
pub fn calc_folder_size(
    paths: &[String],
    progress_cb: Option<FaFolderSizeCallback>,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
) -> Result<(u64, u64, u64), (i32, String)> {
    let cancel_addr = cancel_flag as usize;
    let user_addr = user_data as usize;

    let total_bytes = AtomicU64::new(0);
    let total_files = AtomicU64::new(0);
    let total_folders = AtomicU64::new(0);
    let mut last_report = Instant::now();

    let threads = std::thread::available_parallelism()
        .map(|n| n.get().clamp(2, 8))
        .unwrap_or(4);

    for raw in paths {
        if is_cancelled(cancel_addr) {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }

        let p = Path::new(raw);
        let meta = match std::fs::symlink_metadata(p) {
            Ok(m) => m,
            Err(_) => continue,
        };

        if meta.is_file() {
            total_bytes.fetch_add(meta.len(), Ordering::Relaxed);
            total_files.fetch_add(1, Ordering::Relaxed);
            continue;
        }

        if !meta.is_dir() {
            continue;
        }

        let walker = jwalk::WalkDir::new(p)
            .skip_hidden(false)
            .follow_links(false)
            .parallelism(jwalk::Parallelism::RayonNewPool(threads))
            .process_read_dir(move |_depth, _path, _state, children| {
                if is_cancelled(cancel_addr) {
                    children.clear();
                    return;
                }
                for child_res in children.iter_mut() {
                    if let Ok(entry) = child_res {
                        if entry.file_type().is_dir() {
                            if let Ok(m) = entry.metadata() {
                                if is_reparse_or_symlink(&m) {
                                    entry.read_children_path = None;
                                }
                            }
                        }
                    }
                }
            });

        for entry_res in walker {
            if is_cancelled(cancel_addr) {
                return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
            }
            let Ok(entry) = entry_res else {
                continue;
            };
            let ft = entry.file_type();
            if ft.is_dir() {
                total_folders.fetch_add(1, Ordering::Relaxed);
            } else if ft.is_file() {
                if let Ok(m) = entry.metadata() {
                    total_bytes.fetch_add(m.len(), Ordering::Relaxed);
                }
                total_files.fetch_add(1, Ordering::Relaxed);
            }

            if let Some(cb) = progress_cb {
                if last_report.elapsed() >= Duration::from_millis(100) {
                    last_report = Instant::now();
                    let ret = cb(
                        total_bytes.load(Ordering::Relaxed),
                        total_files.load(Ordering::Relaxed),
                        total_folders.load(Ordering::Relaxed),
                        user_addr as *mut c_void,
                    );
                    if ret != 0 || is_cancelled(cancel_addr) {
                        return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
                    }
                }
            }
        }
    }

    let b = total_bytes.load(Ordering::Relaxed);
    let f = total_files.load(Ordering::Relaxed);
    let d = total_folders.load(Ordering::Relaxed);
    if let Some(cb) = progress_cb {
        cb(b, f, d, user_addr as *mut c_void);
    }

    let _ = FA_OK;
    Ok((b, f, d))
}

/// Fast case-insensitive match supporting both substring and `*`/`?` wildcards.
fn matches_query(name: &str, query_lower: &str, is_wildcard: bool) -> bool {
    if query_lower.is_empty() {
        return true;
    }
    if !is_wildcard {
        // Fast ASCII path avoids heap allocation for ASCII filenames
        if name.is_ascii() && query_lower.is_ascii() {
            let nb = name.as_bytes();
            let qb = query_lower.as_bytes();
            if qb.len() > nb.len() {
                return false;
            }
            return nb
                .windows(qb.len())
                .any(|w| w.iter().zip(qb).all(|(a, b)| a.to_ascii_lowercase() == *b));
        }
        return name.to_lowercase().contains(query_lower);
    }

    let name_lower = name.to_lowercase();
    wildcard_match(
        &name_lower.chars().collect::<Vec<_>>(),
        &query_lower.chars().collect::<Vec<_>>(),
    )
}

fn wildcard_match(text: &[char], pat: &[char]) -> bool {
    let (mut ti, mut pi) = (0usize, 0usize);
    let mut star_idx: Option<usize> = None;
    let mut match_idx: usize = 0;

    while ti < text.len() {
        if pi < pat.len() && (pat[pi] == '?' || pat[pi] == text[ti]) {
            ti += 1;
            pi += 1;
        } else if pi < pat.len() && pat[pi] == '*' {
            star_idx = Some(pi);
            match_idx = ti;
            pi += 1;
        } else if let Some(si) = star_idx {
            pi = si + 1;
            match_idx += 1;
            ti = match_idx;
        } else {
            return false;
        }
    }
    while pi < pat.len() && pat[pi] == '*' {
        pi += 1;
    }
    pi == pat.len()
}

/// Parallel recursive subfolder search with streaming batched JSON callbacks.
pub fn search_subfolders(
    root_path: &Path,
    keyword: &str,
    show_hidden: bool,
    skip_root_direct: bool,
    batch_cb: FaSearchBatchCallback,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
) -> Result<(), (i32, String)> {
    if !root_path.is_dir() {
        return Err((FA_ERR_IO, "Root path is not a directory".to_string()));
    }

    let cancel_addr = cancel_flag as usize;
    let user_addr = user_data as usize;
    let query_lower = keyword.trim().to_lowercase();
    if query_lower.is_empty() {
        return Ok(());
    }
    let is_wildcard = query_lower.contains('*') || query_lower.contains('?');

    let threads = std::thread::available_parallelism()
        .map(|n| n.get().clamp(2, 8))
        .unwrap_or(4);

    let min_depth = if skip_root_direct { 2 } else { 1 };

    let walker = jwalk::WalkDir::new(root_path)
        .min_depth(min_depth)
        .skip_hidden(false)
        .follow_links(false)
        .parallelism(jwalk::Parallelism::RayonNewPool(threads))
        .process_read_dir(move |_depth, _path, _state, children| {
            if is_cancelled(cancel_addr) {
                children.clear();
                return;
            }
            children.retain(|child_res| {
                let Ok(entry) = child_res else {
                    return false;
                };
                if !show_hidden {
                    if let Ok(m) = entry.metadata() {
                        let attrs = metadata_attributes(&m);
                        if (attrs & (FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM)) != 0 {
                            return false;
                        }
                    }
                }
                true
            });
            for child_res in children.iter_mut() {
                if let Ok(entry) = child_res {
                    if entry.file_type().is_dir() {
                        let name = entry.file_name().to_string_lossy();
                        if name.eq_ignore_ascii_case("$Recycle.Bin")
                            || name.eq_ignore_ascii_case("System Volume Information")
                        {
                            entry.read_children_path = None;
                            continue;
                        }
                        if let Ok(m) = entry.metadata() {
                            if is_reparse_or_symlink(&m) {
                                entry.read_children_path = None;
                            }
                        }
                    }
                }
            }
        });

    let mut batch: Vec<SearchHitDto> = Vec::with_capacity(64);
    let mut last_flush = Instant::now();

    let flush = |batch: &mut Vec<SearchHitDto>, last_flush: &mut Instant| -> Result<(), (i32, String)> {
        if batch.is_empty() {
            return Ok(());
        }
        if let Ok(json) = serde_json::to_string(batch) {
            if let Ok(cstr) = CString::new(json) {
                let ret = batch_cb(cstr.as_ptr(), user_addr as *mut c_void);
                if ret != 0 || is_cancelled(cancel_addr) {
                    return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
                }
            }
        }
        batch.clear();
        *last_flush = Instant::now();
        Ok(())
    };

    for entry_res in walker {
        if is_cancelled(cancel_addr) {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }
        let Ok(entry) = entry_res else {
            continue;
        };

        let name_str = entry.file_name().to_string_lossy();
        if !matches_query(&name_str, &query_lower, is_wildcard) {
            continue;
        }

        let is_dir = entry.file_type().is_dir();
        let (size, mtime, attrs) = match entry.metadata() {
            Ok(m) => (
                if is_dir { 0 } else { m.len() },
                metadata_mtime_secs(&m),
                metadata_attributes(&m),
            ),
            Err(_) => (0, 0, 0),
        };

        let full_path: PathBuf = entry.path();
        batch.push(SearchHitDto {
            n: name_str.into_owned(),
            p: full_path.to_string_lossy().into_owned(),
            d: is_dir,
            s: size,
            m: mtime,
            a: attrs,
        });

        if batch.len() >= 40 || last_flush.elapsed() >= Duration::from_millis(100) {
            flush(&mut batch, &mut last_flush)?;
        }
    }

    flush(&mut batch, &mut last_flush)?;
    Ok(())
}

#[derive(Deserialize)]
pub struct SearchOptionsDto {
    pub roots: Vec<String>,
    #[serde(default)]
    pub query: String,
    #[serde(default)]
    pub show_hidden: bool,
    #[serde(default = "default_true")]
    pub include_subfolders: bool,
    #[serde(default)]
    pub skip_root_direct: bool,
    #[serde(default)]
    pub case_sensitive: bool,
    #[serde(default)]
    pub search_content: bool,
    #[serde(default)]
    pub max_content_bytes: u64,
    #[serde(default)]
    pub kind_filter: Option<String>,
    #[serde(default)]
    pub date_filter: Option<String>,
    #[serde(default)]
    pub size_filter: Option<String>,
}

fn default_true() -> bool {
    true
}

#[derive(Clone)]
struct NameTerm {
    text: String,
    text_lower: String,
    is_wildcard: bool,
    negated: bool,
}

#[derive(Clone)]
struct ExtFilter {
    exts: Vec<String>,
    negated: bool,
}

#[derive(Clone)]
struct KindRule {
    kind: &'static str,
    negated: bool,
}

#[derive(Clone)]
struct SizeRule {
    min_bytes: Option<u64>,
    max_bytes: Option<u64>,
    negated: bool,
}

#[derive(Clone)]
struct DateRule {
    min_unix: Option<i64>,
    max_unix: Option<i64>,
    negated: bool,
}

#[derive(Clone)]
struct ContentTerm {
    text: String,
    text_lower: String,
    negated: bool,
}

struct ParsedQuery {
    name_terms: Vec<NameTerm>,
    ext_filters: Vec<ExtFilter>,
    kind_rules: Vec<KindRule>,
    size_rules: Vec<SizeRule>,
    date_rules: Vec<DateRule>,
    content_terms: Vec<ContentTerm>,
    case_sensitive: bool,
    search_content: bool,
}

impl ParsedQuery {
    fn is_empty(&self) -> bool {
        self.name_terms.is_empty()
            && self.ext_filters.is_empty()
            && self.kind_rules.is_empty()
            && self.size_rules.is_empty()
            && self.date_rules.is_empty()
            && self.content_terms.is_empty()
    }

    fn parse(opts: &SearchOptionsDto) -> Self {
        let mut q = Self {
            name_terms: Vec::new(),
            ext_filters: Vec::new(),
            kind_rules: Vec::new(),
            size_rules: Vec::new(),
            date_rules: Vec::new(),
            content_terms: Vec::new(),
            case_sensitive: opts.case_sensitive,
            search_content: opts.search_content,
        };

        if let Some(ref kf) = opts.kind_filter {
            if let Some(k) = normalize_kind(kf) {
                q.kind_rules.push(KindRule {
                    kind: k,
                    negated: false,
                });
            }
        }
        if let Some(ref df) = opts.date_filter {
            if let Some((min_u, max_u)) = parse_date_expr(df) {
                q.date_rules.push(DateRule {
                    min_unix: min_u,
                    max_unix: max_u,
                    negated: false,
                });
            }
        }
        if let Some(ref sf) = opts.size_filter {
            if let Some((min_s, max_s)) = parse_size_expr(sf) {
                q.size_rules.push(SizeRule {
                    min_bytes: min_s,
                    max_bytes: max_s,
                    negated: false,
                });
            }
        }

        for raw_token in tokenize_query(&opts.query) {
            if raw_token.is_empty() {
                continue;
            }
            let (negated, token) = if raw_token.starts_with('-') && raw_token.len() > 1 {
                (true, &raw_token[1..])
            } else {
                (false, raw_token.as_str())
            };

            if let Some(colon_idx) = token.find(':') {
                if colon_idx > 0 && colon_idx + 1 < token.len() {
                    let key = token[..colon_idx].to_ascii_lowercase();
                    let val = unquote(&token[colon_idx + 1..]);
                    match key.as_str() {
                        "ext" | "拡張子" => {
                            let exts: Vec<String> = val
                                .split(',')
                                .map(|s| s.trim().trim_start_matches('.').to_ascii_lowercase())
                                .filter(|s| !s.is_empty())
                                .collect();
                            if !exts.is_empty() {
                                q.ext_filters.push(ExtFilter { exts, negated });
                                continue;
                            }
                        }
                        "kind" | "type" | "種類" => {
                            if let Some(k) = normalize_kind(val) {
                                q.kind_rules.push(KindRule { kind: k, negated });
                                continue;
                            }
                        }
                        "size" | "サイズ" => {
                            if let Some((min_b, max_b)) = parse_size_expr(val) {
                                q.size_rules.push(SizeRule {
                                    min_bytes: min_b,
                                    max_bytes: max_b,
                                    negated,
                                });
                                continue;
                            }
                        }
                        "date" | "modified" | "更新日" => {
                            if let Some((min_u, max_u)) = parse_date_expr(val) {
                                q.date_rules.push(DateRule {
                                    min_unix: min_u,
                                    max_unix: max_u,
                                    negated,
                                });
                                continue;
                            }
                        }
                        "content" | "内容" => {
                            if !val.is_empty() {
                                q.content_terms.push(ContentTerm {
                                    text: val.to_string(),
                                    text_lower: val.to_lowercase(),
                                    negated,
                                });
                                continue;
                            }
                        }
                        _ => {}
                    }
                }
            }

            let clean = unquote(token);
            if !clean.is_empty() {
                let is_wildcard = clean.contains('*') || clean.contains('?');
                q.name_terms.push(NameTerm {
                    text: clean.to_string(),
                    text_lower: clean.to_lowercase(),
                    is_wildcard,
                    negated,
                });
            }
        }

        q
    }

    fn matches_metadata(&self, name: &str, is_dir: bool, size: u64, mtime_unix: i64) -> (bool, bool) {
        if self.is_empty() {
            return (true, false);
        }

        let ext = if is_dir {
            String::new()
        } else {
            Path::new(name)
                .extension()
                .and_then(|s| s.to_str())
                .unwrap_or("")
                .to_ascii_lowercase()
        };

        for ef in &self.ext_filters {
            let hit = !ext.is_empty() && ef.exts.iter().any(|e| e == &ext);
            if if ef.negated { hit } else { !hit } {
                return (false, false);
            }
        }

        for kr in &self.kind_rules {
            let hit = matches_kind(is_dir, &ext, kr.kind);
            if if kr.negated { hit } else { !hit } {
                return (false, false);
            }
        }

        for sr in &self.size_rules {
            let hit = if is_dir {
                false
            } else {
                sr.min_bytes.map_or(true, |m| size >= m) && sr.max_bytes.map_or(true, |m| size <= m)
            };
            if if sr.negated { hit } else { !hit } {
                return (false, false);
            }
        }

        for dr in &self.date_rules {
            let hit = mtime_unix > 0
                && dr.min_unix.map_or(true, |m| mtime_unix >= m)
                && dr.max_unix.map_or(true, |m| mtime_unix <= m);
            if if dr.negated { hit } else { !hit } {
                return (false, false);
            }
        }

        let mut name_matched_all = true;
        for nt in &self.name_terms {
            let hit = matches_name_term(name, nt, self.case_sensitive);
            if if nt.negated { hit } else { !hit } {
                name_matched_all = false;
                break;
            }
        }

        if name_matched_all {
            // If explicit content: terms exist, still need content inspection for files
            let need_content = !is_dir && !self.content_terms.is_empty();
            return (!need_content, need_content);
        }

        // If search_content is enabled and only positive name terms failed, allow fallback to content match
        let has_positive_name = self.name_terms.iter().any(|t| !t.negated);
        let negated_name_failed = self
            .name_terms
            .iter()
            .filter(|t| t.negated)
            .any(|t| matches_name_term(name, t, self.case_sensitive));
        if !is_dir && self.search_content && has_positive_name && !negated_name_failed {
            return (false, true);
        }

        (false, false)
    }

    fn matches_content_bytes(&self, text: &str, name_already_ok: bool) -> bool {
        let text_lower = if self.case_sensitive {
            None
        } else {
            Some(text.to_lowercase())
        };

        for ct in &self.content_terms {
            let hit = if self.case_sensitive {
                text.contains(&ct.text)
            } else {
                text_lower.as_ref().unwrap().contains(&ct.text_lower)
            };
            if if ct.negated { hit } else { !hit } {
                return false;
            }
        }

        if !name_already_ok && self.search_content {
            for nt in &self.name_terms {
                if nt.negated {
                    continue;
                }
                let hit = if self.case_sensitive {
                    text.contains(&nt.text)
                } else {
                    text_lower.as_ref().unwrap().contains(&nt.text_lower)
                };
                if !hit {
                    return false;
                }
            }
        }

        true
    }
}

fn tokenize_query(input: &str) -> Vec<String> {
    let mut tokens = Vec::new();
    let mut current = String::new();
    let mut in_quotes = false;
    for c in input.chars() {
        if c == '"' {
            in_quotes = !in_quotes;
            current.push(c);
        } else if c.is_whitespace() && !in_quotes {
            if !current.is_empty() {
                tokens.push(std::mem::take(&mut current));
            }
        } else {
            current.push(c);
        }
    }
    if !current.is_empty() {
        tokens.push(current);
    }
    tokens
}

fn unquote(s: &str) -> &str {
    if s.len() >= 2 && s.starts_with('"') && s.ends_with('"') {
        &s[1..s.len() - 1]
    } else {
        s
    }
}

fn matches_name_term(name: &str, term: &NameTerm, case_sensitive: bool) -> bool {
    if term.is_wildcard {
        if case_sensitive {
            return wildcard_match(
                &name.chars().collect::<Vec<_>>(),
                &term.text.chars().collect::<Vec<_>>(),
            );
        }
        return wildcard_match(
            &name.to_lowercase().chars().collect::<Vec<_>>(),
            &term.text_lower.chars().collect::<Vec<_>>(),
        );
    }
    if case_sensitive {
        name.contains(&term.text)
    } else {
        matches_query(name, &term.text_lower, false)
    }
}

fn normalize_kind(raw: &str) -> Option<&'static str> {
    match raw.trim().to_ascii_lowercase().as_str() {
        "folder" | "folders" | "dir" | "フォルダー" | "フォルダ" => Some("folder"),
        "image" | "images" | "pic" | "picture" | "pictures" | "photo" | "画像" | "写真" => {
            Some("image")
        }
        "video" | "videos" | "movie" | "動画" | "ビデオ" => Some("video"),
        "audio" | "music" | "sound" | "音声" | "音楽" | "オーディオ" => Some("audio"),
        "document" | "documents" | "doc" | "docs" | "text" | "ドキュメント" | "文書" => {
            Some("document")
        }
        "archive" | "archives" | "zip" | "圧縮" | "アーカイブ" => Some("archive"),
        "executable" | "exe" | "app" | "program" | "アプリ" | "実行ファイル" => {
            Some("executable")
        }
        _ => None,
    }
}

fn matches_kind(is_dir: bool, ext: &str, kind: &str) -> bool {
    if kind == "folder" {
        return is_dir;
    }
    if is_dir {
        return false;
    }
    match kind {
        "image" => matches!(
            ext,
            "jpg"
                | "jpeg"
                | "png"
                | "gif"
                | "bmp"
                | "webp"
                | "svg"
                | "ico"
                | "tif"
                | "tiff"
                | "avif"
                | "heic"
                | "raw"
                | "cr2"
                | "nef"
        ),
        "video" => matches!(
            ext,
            "mp4" | "mkv" | "avi" | "mov" | "wmv" | "flv" | "webm" | "m4v" | "mpg" | "mpeg" | "ts"
        ),
        "audio" => matches!(
            ext,
            "mp3" | "wav" | "flac" | "aac" | "ogg" | "opus" | "wma" | "m4a" | "mid" | "midi"
        ),
        "document" => matches!(
            ext,
            "txt"
                | "md"
                | "pdf"
                | "doc"
                | "docx"
                | "xls"
                | "xlsx"
                | "ppt"
                | "pptx"
                | "csv"
                | "rtf"
                | "odt"
                | "ods"
                | "odp"
                | "json"
                | "xml"
                | "yaml"
                | "yml"
                | "log"
        ),
        "archive" => matches!(
            ext,
            "zip"
                | "7z"
                | "rar"
                | "tar"
                | "gz"
                | "tgz"
                | "bz2"
                | "tbz2"
                | "xz"
                | "txz"
                | "zst"
                | "cab"
                | "iso"
        ),
        "executable" => matches!(
            ext,
            "exe" | "msi" | "msix" | "bat" | "cmd" | "ps1" | "com" | "scr"
        ),
        _ => false,
    }
}

fn parse_size_expr(raw: &str) -> Option<(Option<u64>, Option<u64>)> {
    let s = raw.trim().to_ascii_lowercase();
    match s.as_str() {
        "empty" | "空" => return Some((Some(0), Some(0))),
        "tiny" | "極小" => return Some((Some(1), Some(10 * 1024 - 1))),
        "small" | "小" => return Some((Some(10 * 1024), Some(1024 * 1024 - 1))),
        "medium" | "中" => return Some((Some(1024 * 1024), Some(16 * 1024 * 1024 - 1))),
        "large" | "大" => return Some((Some(16 * 1024 * 1024), Some(128 * 1024 * 1024 - 1))),
        "huge" | "特大" => return Some((Some(128 * 1024 * 1024), None)),
        _ => {}
    }

    if let Some(idx) = s.find("..") {
        let left = &s[..idx];
        let right = &s[idx + 2..];
        let min_b = if left.is_empty() {
            None
        } else {
            parse_byte_size(left)
        };
        let max_b = if right.is_empty() {
            None
        } else {
            parse_byte_size(right)
        };
        if min_b.is_some() || max_b.is_some() {
            return Some((min_b, max_b));
        }
        return None;
    }

    if let Some(rest) = s.strip_prefix(">=") {
        return parse_byte_size(rest).map(|v| (Some(v), None));
    }
    if let Some(rest) = s.strip_prefix("<=") {
        return parse_byte_size(rest).map(|v| (None, Some(v)));
    }
    if let Some(rest) = s.strip_prefix('>') {
        return parse_byte_size(rest).map(|v| (Some(v.saturating_add(1)), None));
    }
    if let Some(rest) = s.strip_prefix('<') {
        return parse_byte_size(rest).map(|v| (None, Some(v.saturating_sub(1))));
    }
    parse_byte_size(&s).map(|v| (Some(v), Some(v)))
}

fn parse_byte_size(raw: &str) -> Option<u64> {
    let mut s = raw.trim().to_ascii_lowercase();
    if s.is_empty() {
        return None;
    }
    let mult: f64 = if s.ends_with("gb") {
        s.truncate(s.len() - 2);
        1024.0 * 1024.0 * 1024.0
    } else if s.ends_with('g') {
        s.truncate(s.len() - 1);
        1024.0 * 1024.0 * 1024.0
    } else if s.ends_with("mb") {
        s.truncate(s.len() - 2);
        1024.0 * 1024.0
    } else if s.ends_with('m') {
        s.truncate(s.len() - 1);
        1024.0 * 1024.0
    } else if s.ends_with("kb") {
        s.truncate(s.len() - 2);
        1024.0
    } else if s.ends_with('k') {
        s.truncate(s.len() - 1);
        1024.0
    } else if s.ends_with('b') {
        s.truncate(s.len() - 1);
        1.0
    } else {
        1.0
    };
    let val: f64 = s.trim().parse().ok()?;
    if val >= 0.0 {
        Some((val * mult) as u64)
    } else {
        None
    }
}

fn parse_date_expr(raw: &str) -> Option<(Option<i64>, Option<i64>)> {
    let s = raw.trim().to_ascii_lowercase();
    let now_secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0);
    let secs_per_day = 86_400i64;
    let today_start = now_secs - (now_secs % secs_per_day);

    match s.as_str() {
        "today" | "今日" => return Some((Some(today_start), Some(today_start + secs_per_day - 1))),
        "yesterday" | "昨日" => {
            return Some((Some(today_start - secs_per_day), Some(today_start - 1)))
        }
        "week" | "thisweek" | "今週" => return Some((Some(today_start - 7 * secs_per_day), None)),
        "month" | "thismonth" | "今月" => {
            return Some((Some(today_start - 30 * secs_per_day), None))
        }
        "year" | "thisyear" | "今年" => {
            return Some((Some(today_start - 365 * secs_per_day), None))
        }
        _ => {}
    }

    if let Some(idx) = s.find("..") {
        let left = &s[..idx];
        let right = &s[idx + 2..];
        let min_u = if left.is_empty() {
            None
        } else {
            parse_ymd_unix(left)
        };
        let max_u = if right.is_empty() {
            None
        } else {
            parse_ymd_unix(right).map(|u| u + secs_per_day - 1)
        };
        if min_u.is_some() || max_u.is_some() {
            return Some((min_u, max_u));
        }
        return None;
    }

    if let Some(rest) = s.strip_prefix(">=") {
        return parse_ymd_unix(rest).map(|u| (Some(u), None));
    }
    if let Some(rest) = s.strip_prefix("<=") {
        return parse_ymd_unix(rest).map(|u| (None, Some(u + secs_per_day - 1)));
    }
    if let Some(rest) = s.strip_prefix('>') {
        return parse_ymd_unix(rest).map(|u| (Some(u + secs_per_day), None));
    }
    if let Some(rest) = s.strip_prefix('<') {
        return parse_ymd_unix(rest).map(|u| (None, Some(u.saturating_sub(1))));
    }
    parse_ymd_unix(&s).map(|u| (Some(u), Some(u + secs_per_day - 1)))
}

fn parse_ymd_unix(raw: &str) -> Option<i64> {
    let parts: Vec<&str> = raw.trim().split(['-', '/']).collect();
    if parts.len() != 3 {
        return None;
    }
    let y: i32 = parts[0].parse().ok()?;
    let m: u8 = parts[1].parse().ok()?;
    let d: u8 = parts[2].parse().ok()?;
    let month = time::Month::try_from(m).ok()?;
    let date = time::Date::from_calendar_date(y, month, d).ok()?;
    Some(date.midnight().assume_utc().unix_timestamp())
}

fn check_file_content(path: &Path, query: &ParsedQuery, name_ok: bool, max_bytes: u64) -> bool {
    let Ok(mut f) = std::fs::File::open(path) else {
        return false;
    };
    let cap = max_bytes.min(8 * 1024 * 1024) as usize;
    let mut probe = [0u8; 4096];
    let n = match f.read(&mut probe) {
        Ok(n) => n,
        Err(_) => return false,
    };
    if n == 0 || probe[..n].contains(&0) {
        return false;
    }

    let mut data = Vec::with_capacity(n.max(16 * 1024));
    data.extend_from_slice(&probe[..n]);
    if data.len() < cap {
        let mut rest = Vec::new();
        if f.take((cap - data.len()) as u64)
            .read_to_end(&mut rest)
            .is_ok()
        {
            data.extend_from_slice(&rest);
        }
    }

    let text = String::from_utf8_lossy(&data);
    query.matches_content_bytes(&text, name_ok)
}

/// Advanced parallel search supporting multi-root, AQS-like filters, and optional file content search.
pub fn search_advanced(
    opts: &SearchOptionsDto,
    batch_cb: FaSearchBatchCallback,
    user_data: *mut c_void,
    cancel_flag: *const AtomicI32,
) -> Result<(), (i32, String)> {
    let parsed = ParsedQuery::parse(opts);
    if parsed.is_empty() {
        return Ok(());
    }

    let cancel_addr = cancel_flag as usize;
    let user_addr = user_data as usize;
    let max_content_bytes = if opts.max_content_bytes == 0 {
        4 * 1024 * 1024
    } else {
        opts.max_content_bytes
    };
    let threads = std::thread::available_parallelism()
        .map(|n| n.get().clamp(2, 8))
        .unwrap_or(4);

    let min_depth = if opts.skip_root_direct { 2 } else { 1 };
    let show_hidden = opts.show_hidden;

    let mut batch: Vec<SearchHitDto> = Vec::with_capacity(64);
    let mut last_flush = Instant::now();

    let flush = |batch: &mut Vec<SearchHitDto>,
                 last_flush: &mut Instant|
     -> Result<(), (i32, String)> {
        if batch.is_empty() {
            return Ok(());
        }
        if let Ok(json) = serde_json::to_string(batch) {
            if let Ok(cstr) = CString::new(json) {
                let ret = batch_cb(cstr.as_ptr(), user_addr as *mut c_void);
                if ret != 0 || is_cancelled(cancel_addr) {
                    return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
                }
            }
        }
        batch.clear();
        *last_flush = Instant::now();
        Ok(())
    };

    for root in &opts.roots {
        if is_cancelled(cancel_addr) {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }
        let root_path = Path::new(root);
        if !root_path.is_dir() {
            continue;
        }

        let mut walker = jwalk::WalkDir::new(root_path)
            .min_depth(min_depth)
            .skip_hidden(false)
            .follow_links(false)
            .parallelism(jwalk::Parallelism::RayonNewPool(threads));

        if !opts.include_subfolders {
            walker = walker.max_depth(1);
        }

        let walker = walker.process_read_dir(move |_depth, _path, _state, children| {
            if is_cancelled(cancel_addr) {
                children.clear();
                return;
            }
            children.retain(|child_res| {
                let Ok(entry) = child_res else {
                    return false;
                };
                if !show_hidden {
                    if let Ok(m) = entry.metadata() {
                        let attrs = metadata_attributes(&m);
                        if (attrs & (FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM)) != 0 {
                            return false;
                        }
                    }
                }
                true
            });
            for child_res in children.iter_mut() {
                if let Ok(entry) = child_res {
                    if entry.file_type().is_dir() {
                        let name = entry.file_name().to_string_lossy();
                        if name.eq_ignore_ascii_case("$Recycle.Bin")
                            || name.eq_ignore_ascii_case("System Volume Information")
                        {
                            entry.read_children_path = None;
                            continue;
                        }
                        if let Ok(m) = entry.metadata() {
                            if is_reparse_or_symlink(&m) {
                                entry.read_children_path = None;
                            }
                        }
                    }
                }
            }
        });

        for entry_res in walker {
            if is_cancelled(cancel_addr) {
                return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
            }
            let Ok(entry) = entry_res else {
                continue;
            };

            let name_str = entry.file_name().to_string_lossy();
            let is_dir = entry.file_type().is_dir();
            let (size, mtime, attrs) = match entry.metadata() {
                Ok(m) => (
                    if is_dir { 0 } else { m.len() },
                    metadata_mtime_secs(&m),
                    metadata_attributes(&m),
                ),
                Err(_) => (0, 0, 0),
            };

            let (meta_ok, need_content) = parsed.matches_metadata(&name_str, is_dir, size, mtime);
            if !meta_ok && !need_content {
                continue;
            }

            let full_path: PathBuf = entry.path();
            if need_content {
                if size == 0 || size > max_content_bytes {
                    continue;
                }
                if !check_file_content(&full_path, &parsed, meta_ok, max_content_bytes) {
                    continue;
                }
            }

            batch.push(SearchHitDto {
                n: name_str.into_owned(),
                p: full_path.to_string_lossy().into_owned(),
                d: is_dir,
                s: size,
                m: mtime,
                a: attrs,
            });

            if batch.len() >= 40 || last_flush.elapsed() >= Duration::from_millis(100) {
                flush(&mut batch, &mut last_flush)?;
            }
        }
    }

    flush(&mut batch, &mut last_flush)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_wildcard_and_substring_matching() {
        assert!(matches_query("FastExplorer.csproj", "fastexplorer", false));
        assert!(matches_query("FastExplorer.csproj", "*.csproj", true));
        assert!(matches_query("FastExplorer.csproj", "fast*proj", true));
        assert!(!matches_query("FastExplorer.csproj", "*.rs", true));
        assert!(matches_query("日本語ファイル.txt", "ファイル", false));
        assert!(matches_query("file12.txt", "file??.txt", true));
        assert!(!matches_query("file123.txt", "file??.txt", true));
    }

    #[test]
    fn test_advanced_query_and_content_search() {
        let dir = std::env::temp_dir().join(format!("fa_adv_search_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("sub")).unwrap();
        std::fs::write(dir.join("report.pdf"), b"%PDF-1.4 dummy").unwrap();
        std::fs::write(dir.join("sub").join("notes.txt"), "FastExplorer advanced query test").unwrap();
        std::fs::write(dir.join("sub").join("photo.png"), vec![0u8; 2048]).unwrap();

        extern "C" fn collect_cb(json_ptr: *const c_char, ud: *mut c_void) -> i32 {
            let s = unsafe { std::ffi::CStr::from_ptr(json_ptr).to_str().unwrap().to_string() };
            let vec = unsafe { &mut *(ud as *mut Vec<String>) };
            vec.push(s);
            0
        }

        // 1. ext: + exclusion
        let opts = SearchOptionsDto {
            roots: vec![dir.to_string_lossy().to_string()],
            query: "ext:pdf,png -photo".to_string(),
            show_hidden: true,
            include_subfolders: true,
            skip_root_direct: false,
            case_sensitive: false,
            search_content: false,
            max_content_bytes: 0,
            kind_filter: None,
            date_filter: None,
            size_filter: None,
        };
        let mut hits = Vec::new();
        search_advanced(&opts, collect_cb, (&mut hits as *mut Vec<String>) as *mut c_void, std::ptr::null()).unwrap();
        let joined = hits.join("");
        assert!(joined.contains("report.pdf"));
        assert!(!joined.contains("photo.png"));

        // 2. content search
        let opts_content = SearchOptionsDto {
            roots: vec![dir.to_string_lossy().to_string()],
            query: "advanced".to_string(),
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
        let mut hits2 = Vec::new();
        search_advanced(&opts_content, collect_cb, (&mut hits2 as *mut Vec<String>) as *mut c_void, std::ptr::null()).unwrap();
        let joined2 = hits2.join("");
        assert!(joined2.contains("notes.txt"));
        assert!(!joined2.contains("report.pdf"));

        let _ = std::fs::remove_dir_all(&dir);
    }
}

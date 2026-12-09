use crate::common::{
    collect_source_tree, is_precompressed_path, ProgressContext, SourceFile, FA_ERR_CANCELLED,
    FA_ERR_IO, FA_OK,
};
use std::collections::BTreeMap;
use std::fs::File;
use std::io::{self, BufReader, BufWriter, Cursor, Read, Write};
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicI64, Ordering};
use std::sync::{mpsc, Arc, Condvar, Mutex};

const STREAM_BUF_SIZE: usize = 256 * 1024;
const PARALLEL_ZIP_MAX_FILE_SIZE: u64 = 16 * 1024 * 1024;
const PARALLEL_ZIP_BATCH_TARGET_BYTES: u64 = 2 * 1024 * 1024;
const PARALLEL_ZIP_BATCH_MAX_FILES: usize = 32;
const PARALLEL_ZIP_MAX_INFLIGHT_BYTES: usize = 96 * 1024 * 1024;
const PARALLEL_GZIP_CHUNK_SIZE: usize = 1024 * 1024;
const PARALLEL_GZIP_MIN_TOTAL_BYTES: i64 = 2 * 1024 * 1024;

/// Bounded byte-budget semaphore so parallel workers cannot exhaust RAM on large archives.
struct ByteBudget {
    state: Mutex<(usize, bool)>, // (used_bytes, aborted)
    limit: usize,
    cv: Condvar,
}

impl ByteBudget {
    fn new(limit: usize) -> Self {
        Self {
            state: Mutex::new((0, false)),
            limit,
            cv: Condvar::new(),
        }
    }

    fn acquire(&self, bytes: usize, ctx: &ProgressContext) -> bool {
        let need = bytes.max(1).min(self.limit);
        let mut guard = self.state.lock().unwrap();
        while guard.0 + need > self.limit && !guard.1 {
            if ctx.is_cancelled() {
                guard.1 = true;
                self.cv.notify_all();
                return false;
            }
            let (g, _) = self
                .cv
                .wait_timeout(guard, std::time::Duration::from_millis(50))
                .unwrap();
            guard = g;
        }
        if guard.1 || ctx.is_cancelled() {
            return false;
        }
        guard.0 += need;
        true
    }

    fn release(&self, bytes: usize) {
        let rel = bytes.max(1).min(self.limit);
        let mut guard = self.state.lock().unwrap();
        guard.0 = guard.0.saturating_sub(rel);
        self.cv.notify_all();
    }

    fn abort(&self) {
        let mut guard = self.state.lock().unwrap();
        guard.1 = true;
        self.cv.notify_all();
    }
}

/// Reader wrapper that reports byte progress and honors pause/cancel during archive encoding.
struct ProgressReader<'a, R: Read> {
    inner: R,
    ctx: &'a ProgressContext,
    bytes_done: &'a AtomicI64,
    files_done: &'a AtomicI32,
    total_bytes: i64,
    total_files: i32,
    file_name: String,
    cancelled: &'a AtomicBool,
}

impl<'a, R: Read> Read for ProgressReader<'a, R> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        if self.ctx.wait_if_paused() {
            self.cancelled.store(true, Ordering::Relaxed);
            return Err(io::Error::new(io::ErrorKind::Interrupted, "Cancelled"));
        }
        let n = self.inner.read(buf)?;
        if n > 0 {
            let b = self.bytes_done.fetch_add(n as i64, Ordering::Relaxed) + n as i64;
            let fd = self.files_done.load(Ordering::Relaxed);
            if self
                .ctx
                .report(b, self.total_bytes, fd, self.total_files, &self.file_name, false)
            {
                self.cancelled.store(true, Ordering::Relaxed);
                return Err(io::Error::new(io::ErrorKind::Interrupted, "Cancelled"));
            }
        }
        Ok(n)
    }
}

/// Build mini-batches of small/medium files for parallel ZIP compression.
fn build_zip_batches<'a>(files: &[&'a SourceFile]) -> Vec<Vec<&'a SourceFile>> {
    let mut batches = Vec::new();
    let mut current = Vec::new();
    let mut current_bytes = 0u64;

    for &src in files {
        if !current.is_empty()
            && (current.len() >= PARALLEL_ZIP_BATCH_MAX_FILES
                || current_bytes + src.size > PARALLEL_ZIP_BATCH_TARGET_BYTES)
        {
            batches.push(current);
            current = Vec::new();
            current_bytes = 0;
        }
        current_bytes += src.size;
        current.push(src);
    }
    if !current.is_empty() {
        batches.push(current);
    }
    batches
}

fn stream_single_file_to_zip<W: Write + io::Seek>(
    zip: &mut zip::ZipWriter<W>,
    src: &SourceFile,
    opts: zip::write::SimpleFileOptions,
    buf: &mut [u8],
    bytes_done: &AtomicI64,
    files_done: &AtomicI32,
    total_bytes: i64,
    total_files: i32,
    ctx: &ProgressContext,
) -> Result<(), (i32, String)> {
    if ctx.wait_if_paused() {
        return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
    }
    let fname = src
        .physical_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("");
    let file_opts = opts.large_file(src.size >= 0xFFFF_FFFF);
    zip.start_file(&src.entry_name, file_opts)
        .map_err(|e| (FA_ERR_IO, e.to_string()))?;

    let mut f = File::open(&src.physical_path).map_err(|e| (FA_ERR_IO, e.to_string()))?;
    loop {
        if ctx.wait_if_paused() {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }
        let n = f.read(buf).map_err(|e| (FA_ERR_IO, e.to_string()))?;
        if n == 0 {
            break;
        }
        zip.write_all(&buf[..n])
            .map_err(|e| (FA_ERR_IO, e.to_string()))?;
        let b = bytes_done.fetch_add(n as i64, Ordering::Relaxed) + n as i64;
        let fd = files_done.load(Ordering::Relaxed);
        if ctx.report(b, total_bytes, fd, total_files, fname, false) {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }
    }
    let fd = files_done.fetch_add(1, Ordering::Relaxed) + 1;
    let b = bytes_done.load(Ordering::Relaxed);
    ctx.report(b, total_bytes, fd, total_files, fname, false);
    Ok(())
}

/// Compress files/directories to ZIP with multi-core parallel worker pipeline and Smart Store.
/// `level`: 0=Store, 1=Fast, 2=Normal, 3=Ultra.
pub fn compress_zip(
    input_paths: &[String],
    dest_zip: &Path,
    level: i32,
    ctx: &ProgressContext,
) -> Result<(), (i32, String)> {
    let collection = collect_source_tree(input_paths);
    let sources = &collection.files;
    let total_bytes: i64 = sources.iter().map(|f| f.size as i64).sum();
    let total_files: i32 = sources.len().max(1) as i32;

    let file = File::create(dest_zip).map_err(|e| (FA_ERR_IO, e.to_string()))?;
    let writer = BufWriter::with_capacity(512 * 1024, file);
    let mut main_zip = zip::ZipWriter::new(writer);

    let (method, comp_level) = match level {
        0 => (zip::CompressionMethod::Stored, None),
        1 => (zip::CompressionMethod::Deflated, Some(1)),
        3 => (zip::CompressionMethod::Deflated, Some(9)),
        _ => (zip::CompressionMethod::Deflated, Some(6)),
    };
    let smart_store_enabled = level == 1 || level == 2;

    let mut base_options = zip::write::SimpleFileOptions::default().compression_method(method);
    if let Some(lv) = comp_level {
        base_options = base_options.compression_level(Some(lv));
    }
    let store_options =
        zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);

    let bytes_done = AtomicI64::new(0);
    let files_done = AtomicI32::new(0);

    // Partition files into parallel-eligible (small/medium compressible) vs direct-stream (huge or Store)
    let mut parallel_files: Vec<&SourceFile> = Vec::new();
    let mut direct_files: Vec<(&SourceFile, bool)> = Vec::new(); // (file, use_store)

    for src in sources {
        let use_store =
            level == 0 || (smart_store_enabled && is_precompressed_path(&src.physical_path));
        if use_store || src.size > PARALLEL_ZIP_MAX_FILE_SIZE {
            direct_files.push((src, use_store));
        } else {
            parallel_files.push(src);
        }
    }

    // Parallel worker path when there are multiple compressible files
    if parallel_files.len() >= 2 {
        let batches = build_zip_batches(&parallel_files);
        let threads = std::thread::available_parallelism()
            .map(|n| n.get().clamp(2, 8))
            .unwrap_or(4);
        let budget = Arc::new(ByteBudget::new(PARALLEL_ZIP_MAX_INFLIGHT_BYTES));
        let (tx, rx) = mpsc::sync_channel::<Result<(Vec<u8>, usize), (i32, String)>>(threads * 2);

        let pool = rayon::ThreadPoolBuilder::new()
            .num_threads(threads)
            .build()
            .map_err(|e| (FA_ERR_IO, e.to_string()))?;

        let worker_err: Mutex<Option<(i32, String)>> = Mutex::new(None);
        let aborted = AtomicBool::new(false);

        std::thread::scope(|scope| {
            // Producer scope: rayon compresses mini-batches into in-memory ZIP archives
            scope.spawn(|| {
                use rayon::prelude::*;
                pool.install(|| {
                    batches.par_iter().for_each(|batch| {
                        if aborted.load(Ordering::Relaxed) || ctx.is_cancelled() {
                            return;
                        }
                        let mut buf = vec![0u8; 128 * 1024];
                        let estimated_mem: usize =
                            batch.iter().map(|s| s.size as usize).sum::<usize>().max(4096);
                        if !budget.acquire(estimated_mem, ctx) {
                            aborted.store(true, Ordering::Relaxed);
                            return;
                        }

                        let mut mem_zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
                        for &src in batch {
                            if aborted.load(Ordering::Relaxed) || ctx.wait_if_paused() {
                                budget.release(estimated_mem);
                                aborted.store(true, Ordering::Relaxed);
                                return;
                            }
                            let fname = src
                                .physical_path
                                .file_name()
                                .and_then(|s| s.to_str())
                                .unwrap_or("");
                            if let Err(e) = mem_zip.start_file(&src.entry_name, base_options) {
                                budget.release(estimated_mem);
                                *worker_err.lock().unwrap() = Some((FA_ERR_IO, e.to_string()));
                                aborted.store(true, Ordering::Relaxed);
                                return;
                            }
                            let mut f = match File::open(&src.physical_path) {
                                Ok(f) => f,
                                Err(e) => {
                                    budget.release(estimated_mem);
                                    *worker_err.lock().unwrap() = Some((FA_ERR_IO, e.to_string()));
                                    aborted.store(true, Ordering::Relaxed);
                                    return;
                                }
                            };
                            loop {
                                if aborted.load(Ordering::Relaxed) || ctx.wait_if_paused() {
                                    budget.release(estimated_mem);
                                    aborted.store(true, Ordering::Relaxed);
                                    return;
                                }
                                let n = match f.read(&mut buf) {
                                    Ok(n) => n,
                                    Err(e) => {
                                        budget.release(estimated_mem);
                                        *worker_err.lock().unwrap() =
                                            Some((FA_ERR_IO, e.to_string()));
                                        aborted.store(true, Ordering::Relaxed);
                                        return;
                                    }
                                };
                                if n == 0 {
                                    break;
                                }
                                if let Err(e) = mem_zip.write_all(&buf[..n]) {
                                    budget.release(estimated_mem);
                                    *worker_err.lock().unwrap() = Some((FA_ERR_IO, e.to_string()));
                                    aborted.store(true, Ordering::Relaxed);
                                    return;
                                }
                                let b = bytes_done.fetch_add(n as i64, Ordering::Relaxed) + n as i64;
                                let fd = files_done.load(Ordering::Relaxed);
                                if ctx.report(b, total_bytes, fd, total_files, fname, false) {
                                    budget.release(estimated_mem);
                                    aborted.store(true, Ordering::Relaxed);
                                    return;
                                }
                            }
                            let fd = files_done.fetch_add(1, Ordering::Relaxed) + 1;
                            let b = bytes_done.load(Ordering::Relaxed);
                            ctx.report(b, total_bytes, fd, total_files, fname, false);
                        }

                        match mem_zip.finish() {
                            Ok(cursor) => {
                                let data = cursor.into_inner();
                                if tx.send(Ok((data, estimated_mem))).is_err() {
                                    budget.release(estimated_mem);
                                }
                            }
                            Err(e) => {
                                budget.release(estimated_mem);
                                *worker_err.lock().unwrap() = Some((FA_ERR_IO, e.to_string()));
                                aborted.store(true, Ordering::Relaxed);
                            }
                        }
                    });
                });
                drop(tx);
            });

            // Consumer (current thread): zero-recompression merge into main_zip
            while let Ok(msg) = rx.recv() {
                match msg {
                    Ok((data, reserved_mem)) => {
                        let res = (|| -> Result<(), (i32, String)> {
                            let sub_archive = zip::ZipArchive::new(Cursor::new(data))
                                .map_err(|e| (FA_ERR_IO, e.to_string()))?;
                            main_zip
                                .merge_archive(sub_archive)
                                .map_err(|e| (FA_ERR_IO, e.to_string()))?;
                            Ok(())
                        })();
                        budget.release(reserved_mem);
                        if let Err(e) = res {
                            aborted.store(true, Ordering::Relaxed);
                            budget.abort();
                            *worker_err.lock().unwrap() = Some(e);
                            break;
                        }
                    }
                    Err(e) => {
                        aborted.store(true, Ordering::Relaxed);
                        budget.abort();
                        *worker_err.lock().unwrap() = Some(e);
                        break;
                    }
                }
            }
        });

        if ctx.is_cancelled() {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }
        if let Some(err) = worker_err.into_inner().unwrap() {
            return Err(err);
        }
    } else {
        for src in parallel_files {
            direct_files.push((src, false));
        }
    }

    // Stream remaining direct files (large files, Smart Store files, or single-file input)
    if !direct_files.is_empty() {
        let mut buf = vec![0u8; STREAM_BUF_SIZE];
        for (src, use_store) in direct_files {
            let opts = if use_store { store_options } else { base_options };
            stream_single_file_to_zip(
                &mut main_zip,
                src,
                opts,
                &mut buf,
                &bytes_done,
                &files_done,
                total_bytes,
                total_files,
                ctx,
            )?;
        }
    }

    // Preserve empty directories
    for empty_dir in &collection.empty_dirs {
        let _ = main_zip.add_directory(empty_dir, store_options);
    }

    main_zip.finish().map_err(|e| (FA_ERR_IO, e.to_string()))?;
    ctx.report(total_bytes, total_bytes, total_files, total_files, "", true);
    let _ = FA_OK;
    Ok(())
}

/// Compress files/directories to 7z (LZMA2) with Smart Store and real-time progress/cancellation.
/// `level`: 0=Store, 1=Fast, 2=Normal, 3=Ultra.
pub fn compress_7z(
    input_paths: &[String],
    dest_7z: &Path,
    level: i32,
    ctx: &ProgressContext,
) -> Result<(), (i32, String)> {
    let collection = collect_source_tree(input_paths);
    let sources = &collection.files;
    let total_bytes: i64 = sources.iter().map(|f| f.size as i64).sum();
    let total_files: i32 = sources.len().max(1) as i32;

    let mut sz =
        sevenz_rust2::SevenZWriter::create(dest_7z).map_err(|e| (FA_ERR_IO, e.to_string()))?;

    let copy_methods = vec![sevenz_rust2::SevenZMethodConfiguration::new(
        sevenz_rust2::SevenZMethod::COPY,
    )];
    let lzma2_methods = if level == 0 {
        copy_methods.clone()
    } else {
        let lzma2_level = match level {
            1 => 1,
            3 => 9,
            _ => 5,
        };
        let options = sevenz_rust2::lzma::LZMA2Options::with_preset(lzma2_level);
        vec![options.into()]
    };
    let smart_store_enabled = level == 1 || level == 2;

    let bytes_done = AtomicI64::new(0);
    let files_done = AtomicI32::new(0);
    let cancelled = AtomicBool::new(false);

    for src in sources {
        if ctx.wait_if_paused() {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }
        let fname = src
            .physical_path
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("");
        if ctx.report(
            bytes_done.load(Ordering::Relaxed),
            total_bytes,
            files_done.load(Ordering::Relaxed),
            total_files,
            fname,
            false,
        ) {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }

        if level == 0 || (smart_store_enabled && is_precompressed_path(&src.physical_path)) {
            sz.set_content_methods(copy_methods.clone());
        } else {
            sz.set_content_methods(lzma2_methods.clone());
        }

        let entry =
            sevenz_rust2::SevenZArchiveEntry::from_path(&src.physical_path, src.entry_name.clone());
        let file = File::open(&src.physical_path).map_err(|e| (FA_ERR_IO, e.to_string()))?;
        let reader = ProgressReader {
            inner: BufReader::with_capacity(STREAM_BUF_SIZE, file),
            ctx,
            bytes_done: &bytes_done,
            files_done: &files_done,
            total_bytes,
            total_files,
            file_name: fname.to_string(),
            cancelled: &cancelled,
        };

        if let Err(e) = sz.push_archive_entry(entry, Some(reader)) {
            if cancelled.load(Ordering::Relaxed) || ctx.is_cancelled() {
                return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
            }
            return Err((FA_ERR_IO, e.to_string()));
        }

        let fd = files_done.fetch_add(1, Ordering::Relaxed) + 1;
        let b = bytes_done.load(Ordering::Relaxed);
        if ctx.report(b, total_bytes, fd, total_files, fname, false) {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }
    }

    // Preserve empty directories
    for empty_dir in &collection.empty_dirs {
        let mut dir_entry = sevenz_rust2::SevenZArchiveEntry::default();
        dir_entry.name = empty_dir.clone();
        dir_entry.is_directory = true;
        let _ = sz.push_archive_entry::<std::io::Empty>(dir_entry, None);
    }

    sz.finish().map_err(|e| (FA_ERR_IO, e.to_string()))?;
    ctx.report(total_bytes, total_bytes, total_files, total_files, "", true);
    Ok(())
}

/// Multi-member parallel GZIP writer (pigz-style, RFC 1952 compliant).
struct ParallelGzipWriter<W: Write + Send + 'static> {
    buffer: Vec<u8>,
    next_seq: u64,
    chunk_tx: Option<mpsc::SyncSender<(u64, Vec<u8>)>>,
    workers: Vec<std::thread::JoinHandle<()>>,
    writer_handle: Option<std::thread::JoinHandle<io::Result<W>>>,
    error: Arc<Mutex<Option<String>>>,
}

impl<W: Write + Send + 'static> ParallelGzipWriter<W> {
    fn new(inner: W, comp: flate2::Compression, threads: usize) -> Self {
        let (chunk_tx, chunk_rx) = mpsc::sync_channel::<(u64, Vec<u8>)>(threads * 2);
        let (out_tx, out_rx) = mpsc::sync_channel::<(u64, Vec<u8>)>(threads * 2);
        let shared_rx = Arc::new(Mutex::new(chunk_rx));
        let error = Arc::new(Mutex::new(None::<String>));

        let mut workers = Vec::with_capacity(threads);
        for _ in 0..threads {
            let rx = Arc::clone(&shared_rx);
            let tx = out_tx.clone();
            let err_ref = Arc::clone(&error);
            workers.push(std::thread::spawn(move || {
                loop {
                    let item = {
                        let guard = rx.lock().unwrap();
                        guard.recv()
                    };
                    let Ok((seq, chunk)) = item else {
                        break;
                    };
                    let mut enc = flate2::write::GzEncoder::new(
                        Vec::with_capacity(chunk.len() / 2 + 64),
                        comp,
                    );
                    if let Err(e) = enc.write_all(&chunk) {
                        *err_ref.lock().unwrap() = Some(e.to_string());
                        break;
                    }
                    match enc.finish() {
                        Ok(compressed) => {
                            if tx.send((seq, compressed)).is_err() {
                                break;
                            }
                        }
                        Err(e) => {
                            *err_ref.lock().unwrap() = Some(e.to_string());
                            break;
                        }
                    }
                }
            }));
        }
        drop(out_tx);

        let writer_handle = std::thread::spawn(move || -> io::Result<W> {
            let mut inner = inner;
            let mut pending: BTreeMap<u64, Vec<u8>> = BTreeMap::new();
            let mut expected_seq = 0u64;

            while let Ok((seq, data)) = out_rx.recv() {
                pending.insert(seq, data);
                while let Some(ready) = pending.remove(&expected_seq) {
                    inner.write_all(&ready)?;
                    expected_seq += 1;
                }
            }
            while let Some(ready) = pending.remove(&expected_seq) {
                inner.write_all(&ready)?;
                expected_seq += 1;
            }
            inner.flush()?;
            Ok(inner)
        });

        Self {
            buffer: Vec::with_capacity(PARALLEL_GZIP_CHUNK_SIZE),
            next_seq: 0,
            chunk_tx: Some(chunk_tx),
            workers,
            writer_handle: Some(writer_handle),
            error,
        }
    }

    fn dispatch_chunk(&mut self, chunk: Vec<u8>) -> io::Result<()> {
        if let Some(msg) = self.error.lock().unwrap().as_ref() {
            return Err(io::Error::new(io::ErrorKind::Other, msg.clone()));
        }
        if let Some(tx) = &self.chunk_tx {
            let seq = self.next_seq;
            self.next_seq += 1;
            tx.send((seq, chunk))
                .map_err(|_| io::Error::new(io::ErrorKind::BrokenPipe, "GZIP worker terminated"))?;
        }
        Ok(())
    }

    fn finish(mut self) -> io::Result<W> {
        if !self.buffer.is_empty() {
            let rem = std::mem::take(&mut self.buffer);
            self.dispatch_chunk(rem)?;
        }
        self.chunk_tx.take();
        for w in self.workers.drain(..) {
            let _ = w.join();
        }
        if let Some(msg) = self.error.lock().unwrap().take() {
            return Err(io::Error::new(io::ErrorKind::Other, msg));
        }
        if let Some(handle) = self.writer_handle.take() {
            return handle
                .join()
                .map_err(|_| io::Error::new(io::ErrorKind::Other, "GZIP writer panicked"))?;
        }
        Err(io::Error::new(
            io::ErrorKind::Other,
            "GZIP writer missing",
        ))
    }
}

impl<W: Write + Send + 'static> Write for ParallelGzipWriter<W> {
    fn write(&mut self, mut buf: &[u8]) -> io::Result<usize> {
        let total = buf.len();
        while !buf.is_empty() {
            let space = PARALLEL_GZIP_CHUNK_SIZE - self.buffer.len();
            let take = space.min(buf.len());
            self.buffer.extend_from_slice(&buf[..take]);
            buf = &buf[take..];

            if self.buffer.len() == PARALLEL_GZIP_CHUNK_SIZE {
                let full = std::mem::replace(
                    &mut self.buffer,
                    Vec::with_capacity(PARALLEL_GZIP_CHUNK_SIZE),
                );
                self.dispatch_chunk(full)?;
            }
        }
        Ok(total)
    }

    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}

/// Compress files/directories to TAR (`gzip_level < 0`) or TAR.GZ (`gzip_level >= 0`).
pub fn compress_tar(
    input_paths: &[String],
    dest_path: &Path,
    gzip_level: i32,
    ctx: &ProgressContext,
) -> Result<(), (i32, String)> {
    let collection = collect_source_tree(input_paths);
    let sources = &collection.files;
    let total_bytes: i64 = sources.iter().map(|f| f.size as i64).sum();
    let total_files: i32 = sources.len().max(1) as i32;

    let file = File::create(dest_path).map_err(|e| (FA_ERR_IO, e.to_string()))?;
    let buf_writer = BufWriter::with_capacity(512 * 1024, file);

    if gzip_level < 0 {
        write_tar_entries(
            buf_writer,
            sources,
            &collection.empty_dirs,
            total_bytes,
            total_files,
            ctx,
        )?;
    } else {
        let comp = match gzip_level {
            0 => flate2::Compression::none(),
            1 => flate2::Compression::fast(),
            3 => flate2::Compression::best(),
            _ => flate2::Compression::default(),
        };
        if gzip_level != 0 && total_bytes >= PARALLEL_GZIP_MIN_TOTAL_BYTES {
            let threads = std::thread::available_parallelism()
                .map(|n| n.get().clamp(2, 8))
                .unwrap_or(4);
            let pgz = ParallelGzipWriter::new(buf_writer, comp, threads);
            let pgz = write_tar_entries(
                pgz,
                sources,
                &collection.empty_dirs,
                total_bytes,
                total_files,
                ctx,
            )?;
            pgz.finish().map_err(|e| (FA_ERR_IO, e.to_string()))?;
        } else {
            let gz = flate2::write::GzEncoder::new(buf_writer, comp);
            let gz = write_tar_entries(
                gz,
                sources,
                &collection.empty_dirs,
                total_bytes,
                total_files,
                ctx,
            )?;
            gz.finish().map_err(|e| (FA_ERR_IO, e.to_string()))?;
        }
    }

    ctx.report(total_bytes, total_bytes, total_files, total_files, "", true);
    Ok(())
}

fn write_tar_entries<W: Write>(
    writer: W,
    sources: &[SourceFile],
    empty_dirs: &[String],
    total_bytes: i64,
    total_files: i32,
    ctx: &ProgressContext,
) -> Result<W, (i32, String)> {
    let mut builder = tar::Builder::new(writer);
    let bytes_done = AtomicI64::new(0);
    let files_done = AtomicI32::new(0);
    let cancelled = AtomicBool::new(false);

    for src in sources {
        if ctx.wait_if_paused() {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }
        let fname = src
            .physical_path
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("");
        if ctx.report(
            bytes_done.load(Ordering::Relaxed),
            total_bytes,
            files_done.load(Ordering::Relaxed),
            total_files,
            fname,
            false,
        ) {
            return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
        }

        let meta = std::fs::metadata(&src.physical_path).map_err(|e| (FA_ERR_IO, e.to_string()))?;
        let mut header = tar::Header::new_gnu();
        header.set_metadata(&meta);
        header.set_cksum();

        let file = File::open(&src.physical_path).map_err(|e| (FA_ERR_IO, e.to_string()))?;
        let reader = ProgressReader {
            inner: BufReader::with_capacity(STREAM_BUF_SIZE, file),
            ctx,
            bytes_done: &bytes_done,
            files_done: &files_done,
            total_bytes,
            total_files,
            file_name: fname.to_string(),
            cancelled: &cancelled,
        };

        if let Err(e) = builder.append_data(&mut header, &src.entry_name, reader) {
            if cancelled.load(Ordering::Relaxed) || ctx.is_cancelled() {
                return Err((FA_ERR_CANCELLED, "Cancelled".to_string()));
            }
            return Err((FA_ERR_IO, e.to_string()));
        }

        files_done.fetch_add(1, Ordering::Relaxed);
    }

    for empty_dir in empty_dirs {
        let mut header = tar::Header::new_gnu();
        header.set_entry_type(tar::EntryType::Directory);
        header.set_mode(0o755);
        header.set_size(0);
        header.set_cksum();
        let _ = builder.append_data(&mut header, empty_dir, std::io::empty());
    }

    builder
        .into_inner()
        .map_err(|e| (FA_ERR_IO, e.to_string()))
}

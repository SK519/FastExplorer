using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using FastExplorer.Models;

namespace FastExplorer.Services
{
    internal sealed class NativeArchiveEntryDto
    {
        [JsonPropertyName("k")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("s")]
        public long Size { get; set; }

        [JsonPropertyName("d")]
        public bool IsDirectory { get; set; }

        [JsonPropertyName("m")]
        public long ModifiedUnixSec { get; set; }

        public DateTime? LastModifiedTime =>
            ModifiedUnixSec > 0
                ? DateTimeOffset.FromUnixTimeSeconds(ModifiedUnixSec).LocalDateTime
                : null;
    }

    internal sealed class NativeSearchHitDto
    {
        [JsonPropertyName("n")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("p")]
        public string FullPath { get; set; } = string.Empty;

        [JsonPropertyName("d")]
        public bool IsDirectory { get; set; }

        [JsonPropertyName("s")]
        public long Size { get; set; }

        [JsonPropertyName("m")]
        public long ModifiedUnixSec { get; set; }

        [JsonPropertyName("a")]
        public uint Attributes { get; set; }

        public DateTime LastModifiedTime =>
            ModifiedUnixSec > 0
                ? DateTimeOffset.FromUnixTimeSeconds(ModifiedUnixSec).LocalDateTime
                : DateTime.MinValue;
    }

    internal sealed class NativeSearchOptionsDto
    {
        [JsonPropertyName("roots")]
        public List<string> Roots { get; set; } = [];

        [JsonPropertyName("query")]
        public string Query { get; set; } = string.Empty;

        [JsonPropertyName("show_hidden")]
        public bool ShowHidden { get; set; }

        [JsonPropertyName("include_subfolders")]
        public bool IncludeSubfolders { get; set; } = true;

        [JsonPropertyName("skip_root_direct")]
        public bool SkipRootDirect { get; set; }

        [JsonPropertyName("case_sensitive")]
        public bool CaseSensitive { get; set; }

        [JsonPropertyName("search_content")]
        public bool SearchContent { get; set; }

        [JsonPropertyName("max_content_bytes")]
        public ulong MaxContentBytes { get; set; } = 4 * 1024 * 1024;

        [JsonPropertyName("kind_filter")]
        public string? KindFilter { get; set; }

        [JsonPropertyName("date_filter")]
        public string? DateFilter { get; set; }

        [JsonPropertyName("size_filter")]
        public string? SizeFilter { get; set; }
    }

    [JsonSerializable(typeof(List<NativeArchiveEntryDto>))]
    [JsonSerializable(typeof(List<NativeSearchHitDto>))]
    [JsonSerializable(typeof(NativeSearchOptionsDto))]
    [JsonSerializable(typeof(List<string>))]
    internal partial class NativeArchiveJsonContext : JsonSerializerContext
    {
    }

    /// <summary>
    /// High-performance Rust native archive engine (fast_archive.dll) P/Invoke bridge.
    /// </summary>
    internal static unsafe partial class NativeArchiveInterop
    {
        private const string DllName = "fast_archive.dll";

        public const int FA_OK = 0;
        public const int FA_ERR_INVALID_ARG = -1;
        public const int FA_ERR_IO = -2;
        public const int FA_ERR_FORMAT = -3;
        public const int FA_ERR_CANCELLED = -4;
        public const int FA_ERR_SIZE_LIMIT = -5;
        public const int FA_ERR_NOT_FOUND = -6;
        public const int FA_ERR_PANIC = -99;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ProgressCallbackDelegate(
            long bytesProcessed,
            long totalBytes,
            int filesProcessed,
            int totalFiles,
            nint currentFileUtf8,
            nint userData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FolderSizeCallbackDelegate(
            ulong totalBytes,
            ulong totalFiles,
            ulong totalFolders,
            nint userData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SearchBatchCallbackDelegate(
            nint batchJsonUtf8,
            nint userData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SearchBinaryBatchCallbackDelegate(
            nint dataPtr,
            nuint dataLen,
            nint userData);

        [LibraryImport(DllName)]
        private static partial uint fa_version();

        [LibraryImport(DllName)]
        private static partial void fa_free_string(nint ptr);

        [LibraryImport(DllName)]
        private static partial void fa_free_buffer(nint ptr, nuint len);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_list_entries(
            string archivePath,
            out nint outJson,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_list_entries_bin(
            string archivePath,
            out nint outData,
            out nuint outLen,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_extract_all(
            string archivePath,
            string destDir,
            nint progressCb,
            nint userData,
            int* cancelFlag,
            int* pauseFlag,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_extract_entry(
            string archivePath,
            string entryKey,
            string destFile,
            ulong maxBytes,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_compress_zip(
            string pathsJson,
            string destZip,
            int level,
            nint progressCb,
            nint userData,
            int* cancelFlag,
            int* pauseFlag,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_compress_7z(
            string pathsJson,
            string dest7z,
            int level,
            nint progressCb,
            nint userData,
            int* cancelFlag,
            int* pauseFlag,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_compress_tar(
            string pathsJson,
            string destTar,
            int gzipLevel,
            nint progressCb,
            nint userData,
            int* cancelFlag,
            int* pauseFlag,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_calc_folder_size(
            string pathsJson,
            nint progressCb,
            nint userData,
            int* cancelFlag,
            out ulong outTotalBytes,
            out ulong outTotalFiles,
            out ulong outTotalFolders,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_search_subfolders(
            string rootPath,
            string keyword,
            int showHidden,
            int skipRootDirect,
            nint batchCb,
            nint userData,
            int* cancelFlag,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_search_advanced(
            string optionsJson,
            nint batchCb,
            nint userData,
            int* cancelFlag,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_search_advanced_bin(
            string optionsJson,
            nint batchCb,
            nint userData,
            int* cancelFlag,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_decode_thumbnail(
            string filePath,
            uint maxSize,
            out nint outData,
            out nuint outLen,
            out uint outWidth,
            out uint outHeight,
            out uint outOrigWidth,
            out uint outOrigHeight,
            out nint outError);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fa_hash_file(
            string filePath,
            int* cancelFlag,
            out nint outSha256Hex,
            out nint outMd5Hex,
            out nint outError);

        private static int _availabilityState; // 0 = unknown, 1 = available, -1 = unavailable
        private static uint _engineVersion;

        public static uint EngineVersion
        {
            get
            {
                _ = IsAvailable;
                return Volatile.Read(ref _engineVersion);
            }
        }

        public static bool IsAvailable
        {
            get
            {
                int state = Volatile.Read(ref _availabilityState);
                if (state != 0) return state == 1;

                try
                {
                    uint ver = fa_version();
                    bool ok = ver >= 1;
                    Volatile.Write(ref _engineVersion, ver);
                    Volatile.Write(ref _availabilityState, ok ? 1 : -1);
                    Debug.WriteLine($"[NativeArchiveInterop] fast_archive.dll loaded (v{ver})");
                    return ok;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[NativeArchiveInterop] fast_archive.dll unavailable: {ex.Message}");
                    Volatile.Write(ref _availabilityState, -1);
                    return false;
                }
            }
        }

        // Cache of recently listed archives to make virtual folder browsing instant (0ms)
        private sealed record CachedArchiveListing(long Length, long LastWriteTicksUtc, List<NativeArchiveEntryDto> Entries);
        private static readonly ConcurrentDictionary<string, CachedArchiveListing> ListingCache = new(StringComparer.OrdinalIgnoreCase);
        private const int MaxCachedArchives = 8;
        private const int MaxCachedTotalEntries = 100_000;

        public static void ClearListingCache()
        {
            ListingCache.Clear();
        }

        private static List<NativeArchiveEntryDto> DecodeArchiveEntriesBin(ReadOnlySpan<byte> data)
        {
            if (data.Length < 4) return new List<NativeArchiveEntryDto>();
            int count = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data);
            var list = new List<NativeArchiveEntryDto>(Math.Min(count, 65536));
            int offset = 4;

            for (int i = 0; i < count && offset + 19 <= data.Length; i++)
            {
                bool isDir = (data[offset] & 1) != 0;
                long size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset + 1, 8));
                long mtime = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset + 9, 8));
                int keyLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 17, 2));
                offset += 19;

                if (offset + keyLen > data.Length) break;
                string key = System.Text.Encoding.UTF8.GetString(data.Slice(offset, keyLen));
                offset += keyLen;

                list.Add(new NativeArchiveEntryDto
                {
                    Key = key,
                    Size = size,
                    IsDirectory = isDir,
                    ModifiedUnixSec = mtime
                });
            }

            return list;
        }

        private static string? ConsumeNativeString(nint ptr)
        {
            if (ptr == nint.Zero) return null;
            try
            {
                return Marshal.PtrToStringUTF8(ptr);
            }
            finally
            {
                fa_free_string(ptr);
            }
        }

        public static List<NativeArchiveEntryDto>? ListEntries(string archivePath)
        {
            if (!IsAvailable || !File.Exists(archivePath)) return null;

            try
            {
                var fi = new FileInfo(archivePath);
                long len = fi.Length;
                long ticks = fi.LastWriteTimeUtc.Ticks;

                if (ListingCache.TryGetValue(archivePath, out var cached) &&
                    cached.Length == len &&
                    cached.LastWriteTicksUtc == ticks)
                {
                    return cached.Entries;
                }

                List<NativeArchiveEntryDto>? entries;
                if (EngineVersion >= 4)
                {
                    int code = fa_list_entries_bin(archivePath, out nint outData, out nuint outLen, out nint outErr);
                    string? err = ConsumeNativeString(outErr);
                    try
                    {
                        if (code != FA_OK || outData == nint.Zero || outLen < 4)
                        {
                            Debug.WriteLine($"[NativeArchiveInterop.ListEntries(bin)] Failed ({code}): {err}");
                            return null;
                        }
                        entries = DecodeArchiveEntriesBin(new ReadOnlySpan<byte>((void*)outData, (int)outLen));
                    }
                    finally
                    {
                        if (outData != nint.Zero)
                        {
                            fa_free_buffer(outData, outLen);
                        }
                    }
                }
                else
                {
                    int code = fa_list_entries(archivePath, out nint outJson, out nint outErr);
                    string? json = ConsumeNativeString(outJson);
                    string? err = ConsumeNativeString(outErr);

                    if (code != FA_OK || string.IsNullOrEmpty(json))
                    {
                        Debug.WriteLine($"[NativeArchiveInterop.ListEntries] Failed ({code}): {err}");
                        return null;
                    }

                    entries = JsonSerializer.Deserialize(json, NativeArchiveJsonContext.Default.ListNativeArchiveEntryDto);
                }
                if (entries != null && entries.Count <= MaxCachedTotalEntries)
                {
                    int currentTotal = 0;
                    foreach (var item in ListingCache.Values)
                    {
                        currentTotal += item.Entries.Count;
                    }
                    if (ListingCache.Count >= MaxCachedArchives || currentTotal + entries.Count > MaxCachedTotalEntries)
                    {
                        ListingCache.Clear();
                    }
                    ListingCache[archivePath] = new CachedArchiveListing(len, ticks, entries);
                }
                return entries;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NativeArchiveInterop.ListEntries] Exception: {ex.Message}");
                return null;
            }
        }

        public static int ExtractAll(
            string archivePath,
            string destDir,
            string customTitle,
            IProgress<FileTransferProgress>? progress,
            FileTransferController? controller,
            out string? error)
        {
            error = null;
            if (!IsAvailable) return FA_ERR_NOT_FOUND;

            string sourceDir = Path.GetDirectoryName(archivePath) ?? "";
            return RunWithProgress(
                customTitle,
                sourceDir,
                destDir,
                progress,
                controller,
                (cbPtr, cancelPtr, pausePtr, out errPtr) =>
                    fa_extract_all(archivePath, destDir, cbPtr, nint.Zero, cancelPtr, pausePtr, out errPtr),
                out error);
        }

        public static int ExtractEntry(
            string archivePath,
            string entryKey,
            string destFile,
            ulong maxBytes,
            out string? error)
        {
            error = null;
            if (!IsAvailable) return FA_ERR_NOT_FOUND;

            int code = fa_extract_entry(archivePath, entryKey, destFile, maxBytes, out nint outErr);
            error = ConsumeNativeString(outErr);
            return code;
        }

        public static int CompressZip(
            List<string> paths,
            string destZip,
            ArchiveCompressionLevel level,
            string destDir,
            IProgress<FileTransferProgress>? progress,
            FileTransferController? controller,
            out string? error)
        {
            error = null;
            if (!IsAvailable) return FA_ERR_NOT_FOUND;

            string pathsJson = JsonSerializer.Serialize(paths, NativeArchiveJsonContext.Default.ListString);
            string srcDir = paths.Count > 0 ? (Path.GetDirectoryName(paths[0]) ?? "") : "";
            return RunWithProgress(
                "ZIPに圧縮中",
                srcDir,
                destDir,
                progress,
                controller,
                (cbPtr, cancelPtr, pausePtr, out errPtr) =>
                    fa_compress_zip(pathsJson, destZip, (int)level, cbPtr, nint.Zero, cancelPtr, pausePtr, out errPtr),
                out error);
        }

        public static int Compress7z(
            List<string> paths,
            string dest7z,
            ArchiveCompressionLevel level,
            string destDir,
            IProgress<FileTransferProgress>? progress,
            FileTransferController? controller,
            out string? error)
        {
            error = null;
            if (!IsAvailable) return FA_ERR_NOT_FOUND;

            string pathsJson = JsonSerializer.Serialize(paths, NativeArchiveJsonContext.Default.ListString);
            string srcDir = paths.Count > 0 ? (Path.GetDirectoryName(paths[0]) ?? "") : "";
            return RunWithProgress(
                "7-Zipに圧縮中",
                srcDir,
                destDir,
                progress,
                controller,
                (cbPtr, cancelPtr, pausePtr, out errPtr) =>
                    fa_compress_7z(pathsJson, dest7z, (int)level, cbPtr, nint.Zero, cancelPtr, pausePtr, out errPtr),
                out error);
        }

        public static int CompressTar(
            List<string> paths,
            string destTar,
            int gzipLevel,
            string title,
            string destDir,
            IProgress<FileTransferProgress>? progress,
            FileTransferController? controller,
            out string? error)
        {
            error = null;
            if (!IsAvailable) return FA_ERR_NOT_FOUND;

            string pathsJson = JsonSerializer.Serialize(paths, NativeArchiveJsonContext.Default.ListString);
            string srcDir = paths.Count > 0 ? (Path.GetDirectoryName(paths[0]) ?? "") : "";
            return RunWithProgress(
                title,
                srcDir,
                destDir,
                progress,
                controller,
                (cbPtr, cancelPtr, pausePtr, out errPtr) =>
                    fa_compress_tar(pathsJson, destTar, gzipLevel, cbPtr, nint.Zero, cancelPtr, pausePtr, out errPtr),
                out error);
        }

        private delegate int NativeOp(nint cbPtr, int* cancelPtr, int* pausePtr, out nint outErr);

        private static int RunWithProgress(
            string customTitle,
            string sourceDir,
            string destDir,
            IProgress<FileTransferProgress>? progress,
            FileTransferController? controller,
            NativeOp operation,
            out string? error)
        {
            var sw = Stopwatch.StartNew();
            var progressState = new FileTransferProgress
            {
                CustomTitle = customTitle,
                SourceDirectory = sourceDir,
                DestinationDirectory = destDir,
                IsSizeCalculating = false
            };

            int cancelFlag = controller?.IsCancelled == true ? 1 : 0;
            int pauseFlag = controller?.IsPaused == true ? 1 : 0;

            // Pin flags in unmanaged memory so Rust worker threads can safely read them atomically
            nint flagsMem = Marshal.AllocHGlobal(sizeof(int) * 2);
            int* pCancel = (int*)flagsMem;
            int* pPause = (int*)flagsMem + 1;
            Volatile.Write(ref *pCancel, cancelFlag);
            Volatile.Write(ref *pPause, pauseFlag);

            using var cancelReg = controller?.CancellationToken.Register(() => Volatile.Write(ref *pCancel, 1));

            ProgressCallbackDelegate callback = (bytesProcessed, totalBytes, filesProcessed, totalFiles, fileUtf8, _) =>
            {
                if (controller != null)
                {
                    if (controller.IsCancelled)
                    {
                        Volatile.Write(ref *pCancel, 1);
                        return 1;
                    }
                    if (controller.IsPaused)
                    {
                        try
                        {
                            controller.WaitIfPaused();
                        }
                        catch (OperationCanceledException)
                        {
                            Volatile.Write(ref *pCancel, 1);
                            return 1;
                        }
                    }
                    if (controller.IsCancelled)
                    {
                        Volatile.Write(ref *pCancel, 1);
                        return 1;
                    }
                }

                string fileName = fileUtf8 != nint.Zero ? (Marshal.PtrToStringUTF8(fileUtf8) ?? "") : "";
                progressState.CurrentFileName = fileName;
                progressState.TotalBytes = totalBytes;
                progressState.BytesTransferred = bytesProcessed;
                progressState.TotalFiles = Math.Max(1, totalFiles);
                progressState.FilesTransferred = filesProcessed;

                double elapsedSec = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                progressState.BytesPerSecond = bytesProcessed / elapsedSec;
                if (progressState.BytesPerSecond > 0 && totalBytes > bytesProcessed)
                {
                    progressState.EstimatedTimeRemaining = TimeSpan.FromSeconds((totalBytes - bytesProcessed) / progressState.BytesPerSecond);
                }
                else
                {
                    progressState.EstimatedTimeRemaining = TimeSpan.Zero;
                }

                progress?.Report(progressState);
                return 0;
            };

            nint cbPtr = Marshal.GetFunctionPointerForDelegate(callback);
            try
            {
                int code = operation(cbPtr, pCancel, pPause, out nint errPtr);
                error = ConsumeNativeString(errPtr);
                GC.KeepAlive(callback);
                return code;
            }
            finally
            {
                Marshal.FreeHGlobal(flagsMem);
            }
        }

        public static bool TryDecodeThumbnailBgra8(
            string filePath,
            uint maxSize,
            out byte[]? rentedBuffer,
            out int byteLen,
            out int width,
            out int height,
            out uint origWidth,
            out uint origHeight)
        {
            rentedBuffer = null;
            byteLen = 0;
            width = 0;
            height = 0;
            origWidth = 0;
            origHeight = 0;

            if (EngineVersion < 5 || string.IsNullOrWhiteSpace(filePath))
                return false;

            nint outData = nint.Zero;
            nuint outLen = 0;
            try
            {
                int code = fa_decode_thumbnail(
                    filePath,
                    maxSize,
                    out outData,
                    out outLen,
                    out uint w,
                    out uint h,
                    out origWidth,
                    out origHeight,
                    out nint errPtr);
                _ = ConsumeNativeString(errPtr);

                if (code != FA_OK || outData == nint.Zero || outLen == 0 || outLen > int.MaxValue || w == 0 || h == 0)
                    return false;

                byteLen = (int)outLen;
                width = (int)w;
                height = (int)h;
                rentedBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(byteLen);
                new ReadOnlySpan<byte>((void*)outData, byteLen).CopyTo(rentedBuffer);
                return true;
            }
            catch
            {
                if (rentedBuffer != null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rentedBuffer);
                    rentedBuffer = null;
                }
                return false;
            }
            finally
            {
                if (outData != nint.Zero)
                {
                    fa_free_buffer(outData, outLen);
                }
            }
        }

        public static bool TryHashFile(
            string filePath,
            CancellationToken ct,
            out string sha256,
            out string md5)
        {
            sha256 = string.Empty;
            md5 = string.Empty;

            if (EngineVersion < 5 || string.IsNullOrWhiteSpace(filePath))
                return false;

            nint flagMem = Marshal.AllocHGlobal(sizeof(int));
            int* pCancel = (int*)flagMem;
            Volatile.Write(ref *pCancel, ct.IsCancellationRequested ? 1 : 0);

            using var reg = ct.Register(() => Volatile.Write(ref *pCancel, 1));
            try
            {
                int code = fa_hash_file(
                    filePath,
                    pCancel,
                    out nint outSha,
                    out nint outMd5,
                    out nint outErr);

                string? s = ConsumeNativeString(outSha);
                string? m = ConsumeNativeString(outMd5);
                _ = ConsumeNativeString(outErr);

                if (code == FA_OK && !string.IsNullOrEmpty(s) && !string.IsNullOrEmpty(m))
                {
                    sha256 = s;
                    md5 = m;
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(flagMem);
            }
        }
    }
}

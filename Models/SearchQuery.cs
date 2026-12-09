using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace FastExplorer.Models
{
    public sealed class SearchFilterOptions
    {
        public string KindFilter { get; set; } = string.Empty;
        public string DateFilter { get; set; } = string.Empty;
        public string SizeFilter { get; set; } = string.Empty;
        public bool CaseSensitive { get; set; }
        public bool SearchContent { get; set; }
        public bool IncludeSubfolders { get; set; } = true;

        public bool HasStructuredFilter =>
            !string.IsNullOrWhiteSpace(KindFilter) ||
            !string.IsNullOrWhiteSpace(DateFilter) ||
            !string.IsNullOrWhiteSpace(SizeFilter);
    }

    public sealed class SearchQuery
    {
        private readonly record struct NameTerm(string Text, bool IsWildcard, bool Negated);
        private readonly record struct ExtFilter(HashSet<string> Extensions, bool Negated);
        private readonly record struct KindRule(string Kind, bool Negated);
        private readonly record struct SizeRule(long? MinBytes, long? MaxBytes, bool Negated);
        private readonly record struct DateRule(DateTime? MinLocal, DateTime? MaxLocal, bool Negated);

        private readonly List<NameTerm> _nameTerms = [];
        private readonly List<ExtFilter> _extFilters = [];
        private readonly List<KindRule> _kindRules = [];
        private readonly List<SizeRule> _sizeRules = [];
        private readonly List<DateRule> _dateRules = [];
        private readonly List<(string Text, bool Negated)> _contentTerms = [];
        private readonly bool _caseSensitive;
        private readonly bool _searchContent;

        public bool HasContentTerms => _contentTerms.Count > 0 || (_searchContent && _nameTerms.Count > 0);
        public bool IsEmpty =>
            _nameTerms.Count == 0 &&
            _extFilters.Count == 0 &&
            _kindRules.Count == 0 &&
            _sizeRules.Count == 0 &&
            _dateRules.Count == 0 &&
            _contentTerms.Count == 0;

        private SearchQuery(bool caseSensitive, bool searchContent)
        {
            _caseSensitive = caseSensitive;
            _searchContent = searchContent;
        }

        public static SearchQuery Parse(string? rawQuery, SearchFilterOptions? options = null)
        {
            var opts = options ?? new SearchFilterOptions();
            var q = new SearchQuery(opts.CaseSensitive, opts.SearchContent);

            if (!string.IsNullOrWhiteSpace(opts.KindFilter))
            {
                if (TryNormalizeKind(opts.KindFilter, out var normKind))
                {
                    q._kindRules.Add(new KindRule(normKind, false));
                }
            }
            if (!string.IsNullOrWhiteSpace(opts.DateFilter))
            {
                if (TryParseDateExpr(opts.DateFilter, out var minD, out var maxD))
                {
                    q._dateRules.Add(new DateRule(minD, maxD, false));
                }
            }
            if (!string.IsNullOrWhiteSpace(opts.SizeFilter))
            {
                if (TryParseSizeExpr(opts.SizeFilter, out var minS, out var maxS))
                {
                    q._sizeRules.Add(new SizeRule(minS, maxS, false));
                }
            }

            if (string.IsNullOrWhiteSpace(rawQuery))
            {
                return q;
            }

            foreach (var rawToken in Tokenize(rawQuery))
            {
                if (string.IsNullOrWhiteSpace(rawToken)) continue;

                bool negated = rawToken.StartsWith('-') && rawToken.Length > 1;
                string token = negated ? rawToken[1..] : rawToken;

                int colonIdx = token.IndexOf(':');
                if (colonIdx > 0 && colonIdx < token.Length - 1)
                {
                    string key = token[..colonIdx].ToLowerInvariant();
                    string val = Unquote(token[(colonIdx + 1)..]);

                    switch (key)
                    {
                        case "ext":
                        case "拡張子":
                            {
                                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var part in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                {
                                    string e = part.TrimStart('.').ToLowerInvariant();
                                    if (!string.IsNullOrEmpty(e)) set.Add(e);
                                }
                                if (set.Count > 0)
                                {
                                    q._extFilters.Add(new ExtFilter(set, negated));
                                    continue;
                                }
                                break;
                            }
                        case "kind":
                        case "type":
                        case "種類":
                            if (TryNormalizeKind(val, out var k))
                            {
                                q._kindRules.Add(new KindRule(k, negated));
                                continue;
                            }
                            break;
                        case "size":
                        case "サイズ":
                            if (TryParseSizeExpr(val, out var minS, out var maxS))
                            {
                                q._sizeRules.Add(new SizeRule(minS, maxS, negated));
                                continue;
                            }
                            break;
                        case "date":
                        case "modified":
                        case "更新日":
                            if (TryParseDateExpr(val, out var minD, out var maxD))
                            {
                                q._dateRules.Add(new DateRule(minD, maxD, negated));
                                continue;
                            }
                            break;
                        case "content":
                        case "内容":
                            if (!string.IsNullOrEmpty(val))
                            {
                                q._contentTerms.Add((val, negated));
                                continue;
                            }
                            break;
                    }
                }

                string cleanTerm = Unquote(token);
                if (!string.IsNullOrEmpty(cleanTerm))
                {
                    bool isWild = cleanTerm.Contains('*') || cleanTerm.Contains('?');
                    q._nameTerms.Add(new NameTerm(cleanTerm, isWild, negated));
                }
            }

            return q;
        }

        public bool Matches(FileItem item)
        {
            if (IsEmpty) return true;

            string name = item.Name ?? string.Empty;
            string ext = item.IsDirectory ? string.Empty : Path.GetExtension(name).TrimStart('.').ToLowerInvariant();

            foreach (var ef in _extFilters)
            {
                bool hit = !string.IsNullOrEmpty(ext) && ef.Extensions.Contains(ext);
                if (ef.Negated ? hit : !hit) return false;
            }

            foreach (var kr in _kindRules)
            {
                bool hit = MatchesKind(item.IsDirectory, ext, kr.Kind);
                if (kr.Negated ? hit : !hit) return false;
            }

            foreach (var sr in _sizeRules)
            {
                bool hit;
                if (item.IsDirectory)
                {
                    hit = false;
                }
                else
                {
                    long size = Math.Max(0, item.SizeInBytes);
                    hit = (!sr.MinBytes.HasValue || size >= sr.MinBytes.Value) &&
                          (!sr.MaxBytes.HasValue || size <= sr.MaxBytes.Value);
                }
                if (sr.Negated ? hit : !hit) return false;
            }

            foreach (var dr in _dateRules)
            {
                bool hit = item.DateModified != DateTime.MinValue &&
                           (!dr.MinLocal.HasValue || item.DateModified >= dr.MinLocal.Value) &&
                           (!dr.MaxLocal.HasValue || item.DateModified <= dr.MaxLocal.Value);
                if (dr.Negated ? hit : !hit) return false;
            }

            var cmp = _caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            foreach (var nt in _nameTerms)
            {
                bool hit = nt.IsWildcard
                    ? WildcardMatch(name, nt.Text, _caseSensitive)
                    : name.Contains(nt.Text, cmp);
                if (nt.Negated ? hit : !hit) return false;
            }

            return true;
        }

        private static List<string> Tokenize(string input)
        {
            var tokens = new List<string>();
            var current = new System.Text.StringBuilder();
            bool inQuotes = false;

            foreach (char c in input)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    current.Append(c);
                }
                else if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (current.Length > 0)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
            }
            return tokens;
        }

        private static string Unquote(string s)
        {
            if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            {
                return s[1..^1];
            }
            return s;
        }

        public static bool WildcardMatch(string text, string pattern, bool caseSensitive)
        {
            int ti = 0, pi = 0;
            int starIdx = -1;
            int matchIdx = 0;

            while (ti < text.Length)
            {
                if (pi < pattern.Length && (pattern[pi] == '?' || CharsEqual(text[ti], pattern[pi], caseSensitive)))
                {
                    ti++;
                    pi++;
                }
                else if (pi < pattern.Length && pattern[pi] == '*')
                {
                    starIdx = pi;
                    matchIdx = ti;
                    pi++;
                }
                else if (starIdx != -1)
                {
                    pi = starIdx + 1;
                    matchIdx++;
                    ti = matchIdx;
                }
                else
                {
                    return false;
                }
            }

            while (pi < pattern.Length && pattern[pi] == '*')
            {
                pi++;
            }

            return pi == pattern.Length;
        }

        private static bool CharsEqual(char a, char b, bool caseSensitive)
        {
            return caseSensitive
                ? a == b
                : char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
        }

        private static bool TryNormalizeKind(string raw, out string kind)
        {
            kind = raw.Trim().ToLowerInvariant() switch
            {
                "folder" or "folders" or "dir" or "フォルダー" or "フォルダ" => "folder",
                "image" or "images" or "pic" or "picture" or "pictures" or "photo" or "画像" or "写真" => "image",
                "video" or "videos" or "movie" or "動画" or "ビデオ" => "video",
                "audio" or "music" or "sound" or "音声" or "音楽" or "オーディオ" => "audio",
                "document" or "documents" or "doc" or "docs" or "text" or "ドキュメント" or "文書" => "document",
                "archive" or "archives" or "zip" or "圧縮" or "アーカイブ" => "archive",
                "executable" or "exe" or "app" or "program" or "アプリ" or "実行ファイル" => "executable",
                _ => string.Empty
            };
            return !string.IsNullOrEmpty(kind);
        }

        private static bool MatchesKind(bool isDirectory, string ext, string kind)
        {
            if (kind == "folder") return isDirectory;
            if (isDirectory) return false;

            return kind switch
            {
                "image" => ext is "jpg" or "jpeg" or "png" or "gif" or "bmp" or "webp" or "svg" or "ico" or "tif" or "tiff" or "avif" or "heic" or "raw" or "cr2" or "nef",
                "video" => ext is "mp4" or "mkv" or "avi" or "mov" or "wmv" or "flv" or "webm" or "m4v" or "mpg" or "mpeg" or "ts",
                "audio" => ext is "mp3" or "wav" or "flac" or "aac" or "ogg" or "opus" or "wma" or "m4a" or "mid" or "midi",
                "document" => ext is "txt" or "md" or "pdf" or "doc" or "docx" or "xls" or "xlsx" or "ppt" or "pptx" or "csv" or "rtf" or "odt" or "ods" or "odp" or "json" or "xml" or "yaml" or "yml" or "log",
                "archive" => ext is "zip" or "7z" or "rar" or "tar" or "gz" or "tgz" or "bz2" or "tbz2" or "xz" or "txz" or "zst" or "cab" or "iso",
                "executable" => ext is "exe" or "msi" or "msix" or "bat" or "cmd" or "ps1" or "com" or "scr",
                _ => false
            };
        }

        private static bool TryParseSizeExpr(string raw, out long? minBytes, out long? maxBytes)
        {
            minBytes = null;
            maxBytes = null;
            string s = raw.Trim().ToLowerInvariant();

            switch (s)
            {
                case "empty":
                case "空":
                    minBytes = 0; maxBytes = 0; return true;
                case "tiny":
                case "極小":
                    minBytes = 1; maxBytes = 10 * 1024 - 1; return true;
                case "small":
                case "小":
                    minBytes = 10 * 1024; maxBytes = 1024 * 1024 - 1; return true;
                case "medium":
                case "中":
                    minBytes = 1024 * 1024; maxBytes = 16L * 1024 * 1024 - 1; return true;
                case "large":
                case "大":
                    minBytes = 16L * 1024 * 1024; maxBytes = 128L * 1024 * 1024 - 1; return true;
                case "huge":
                case "特大":
                    minBytes = 128L * 1024 * 1024; return true;
            }

            int rangeIdx = s.IndexOf("..", StringComparison.Ordinal);
            if (rangeIdx >= 0)
            {
                string left = s[..rangeIdx];
                string right = s[(rangeIdx + 2)..];
                if (!string.IsNullOrEmpty(left) && TryParseByteSize(left, out long l)) minBytes = l;
                if (!string.IsNullOrEmpty(right) && TryParseByteSize(right, out long r)) maxBytes = r;
                return minBytes.HasValue || maxBytes.HasValue;
            }

            if (s.StartsWith(">=") && TryParseByteSize(s[2..], out long ge)) { minBytes = ge; return true; }
            if (s.StartsWith("<=") && TryParseByteSize(s[2..], out long le)) { maxBytes = le; return true; }
            if (s.StartsWith('>') && TryParseByteSize(s[1..], out long gt)) { minBytes = gt + 1; return true; }
            if (s.StartsWith('<') && TryParseByteSize(s[1..], out long lt)) { maxBytes = Math.Max(0, lt - 1); return true; }
            if (TryParseByteSize(s, out long exact)) { minBytes = exact; maxBytes = exact; return true; }
            return false;
        }

        private static bool TryParseByteSize(string raw, out long bytes)
        {
            bytes = 0;
            string s = raw.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(s)) return false;

            long mult = 1;
            if (s.EndsWith("gb") || s.EndsWith('g')) { mult = 1024L * 1024 * 1024; s = s.TrimEnd('g', 'b'); }
            else if (s.EndsWith("mb") || s.EndsWith('m')) { mult = 1024L * 1024; s = s.TrimEnd('m', 'b'); }
            else if (s.EndsWith("kb") || s.EndsWith('k')) { mult = 1024L; s = s.TrimEnd('k', 'b'); }
            else if (s.EndsWith('b')) { s = s.TrimEnd('b'); }

            if (double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val) && val >= 0)
            {
                bytes = (long)(val * mult);
                return true;
            }
            return false;
        }

        private static bool TryParseDateExpr(string raw, out DateTime? minLocal, out DateTime? maxLocal)
        {
            minLocal = null;
            maxLocal = null;
            string s = raw.Trim().ToLowerInvariant();
            DateTime today = DateTime.Today;

            switch (s)
            {
                case "today":
                case "今日":
                    minLocal = today; maxLocal = today.AddDays(1).AddTicks(-1); return true;
                case "yesterday":
                case "昨日":
                    minLocal = today.AddDays(-1); maxLocal = today.AddTicks(-1); return true;
                case "week":
                case "thisweek":
                case "今週":
                    minLocal = today.AddDays(-7); return true;
                case "month":
                case "thismonth":
                case "今月":
                    minLocal = new DateTime(today.Year, today.Month, 1); return true;
                case "year":
                case "thisyear":
                case "今年":
                    minLocal = new DateTime(today.Year, 1, 1); return true;
            }

            int rangeIdx = s.IndexOf("..", StringComparison.Ordinal);
            if (rangeIdx >= 0)
            {
                string left = s[..rangeIdx];
                string right = s[(rangeIdx + 2)..];
                if (DateTime.TryParse(left, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ld)) minLocal = ld.Date;
                if (DateTime.TryParse(right, CultureInfo.InvariantCulture, DateTimeStyles.None, out var rd)) maxLocal = rd.Date.AddDays(1).AddTicks(-1);
                return minLocal.HasValue || maxLocal.HasValue;
            }

            if (s.StartsWith(">=") && DateTime.TryParse(s[2..], CultureInfo.InvariantCulture, DateTimeStyles.None, out var ge)) { minLocal = ge.Date; return true; }
            if (s.StartsWith("<=") && DateTime.TryParse(s[2..], CultureInfo.InvariantCulture, DateTimeStyles.None, out var le)) { maxLocal = le.Date.AddDays(1).AddTicks(-1); return true; }
            if (s.StartsWith('>') && DateTime.TryParse(s[1..], CultureInfo.InvariantCulture, DateTimeStyles.None, out var gt)) { minLocal = gt.Date.AddDays(1); return true; }
            if (s.StartsWith('<') && DateTime.TryParse(s[1..], CultureInfo.InvariantCulture, DateTimeStyles.None, out var lt)) { maxLocal = lt.Date.AddTicks(-1); return true; }
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            {
                minLocal = exact.Date;
                maxLocal = exact.Date.AddDays(1).AddTicks(-1);
                return true;
            }
            return false;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace DocHub
{
    /// <summary>PDF 拆分方式：每页一个文件、每 N 页一个文件，或按自定义页码区间。</summary>
    public enum PdfSplitMode
    {
        EveryPage = 0,
        EveryNPages = 1,
        CustomRanges = 2
    }

    /// <summary>自定义页码区间；End 为 null 表示直到 PDF 末页。</summary>
    public readonly record struct PdfPageRange(int Start, int? End);

    public sealed record PdfSplitOptions
    {
        public PdfSplitMode Mode { get; init; } = PdfSplitMode.EveryPage;

        /// <summary>每份页数，仅在 EveryNPages 模式下生效。</summary>
        public int PagesPerFile { get; init; } = 1;

        /// <summary>自定义页码，如 "1-10, 11-20, 21-X"；X 表示末页。</summary>
        public string CustomRanges { get; init; } = string.Empty;

        public int ResolvePagesPerFile() => Mode switch
        {
            PdfSplitMode.EveryNPages => Math.Clamp(PagesPerFile, 1, 500),
            _ => 1
        };
    }

    public sealed record PdfSplitFileResult(
        string Source, IReadOnlyList<string> Outputs, string? Error)
    {
        public bool Succeeded => Error == null && Outputs.Count > 0;
    }

    public sealed record PdfSplitProgress(
        int FileIndex, int FileCount, string FileName, int ChunkIndex, int ChunkCount, int Percent);

    public sealed record PdfSplitResult(
        IReadOnlyList<PdfSplitFileResult> Files,
        int OutputCount,
        int FailedCount,
        bool Cancelled,
        TimeSpan Elapsed)
    {
        public int SucceededCount => Files.Count(file => file.Error == null);
    }

    public sealed class PdfSplitException : Exception
    {
        public PdfSplitException(string message) : base(message) { }
    }

    /// <summary>PDF 拆分：逐页复制到新文档，保留原页面内容；源 PDF 始终只读。</summary>
    public static class PdfSplitEngine
    {
        public const int MinPagesPerFile = 1;
        public const int MaxPagesPerFile = 500;
        public const int MaxRangesPerFile = 500;
        private const int MaxPageNumber = 1_000_000;

        public static PdfSplitResult Run(
            IReadOnlyList<string> files,
            string outputFolder,
            PdfSplitOptions options,
            IProgress<PdfSplitProgress>? progress,
            CancellationToken token,
            IReadOnlyDictionary<string, string>? passwords)
        {
            if (files == null || files.Count == 0)
                throw new PdfSplitException(Loc.T(Txt.SplitNoFiles));
            if (string.IsNullOrWhiteSpace(outputFolder))
                throw new PdfSplitException(Loc.T(Txt.SplitNeedFolder));

            options ??= new PdfSplitOptions();
            Directory.CreateDirectory(outputFolder);

            var results = new List<PdfSplitFileResult>(files.Count);
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stopwatch = Stopwatch.StartNew();
            bool cancelled = false;
            int outputCount = 0;

            for (int fileIndex = 0; fileIndex < files.Count; fileIndex++)
            {
                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                string file = files[fileIndex];
                string fileName = Path.GetFileName(file);
                var outputs = new List<string>();
                string? error = null;

                try
                {
                    if (!File.Exists(file))
                        throw new PdfSplitException(Loc.T(Txt.SplitUnreadable, fileName));

                    string? password = null;
                    passwords?.TryGetValue(file, out password);
                    using PdfDocument input = PdfReader.Open(
                        file, password ?? string.Empty, PdfDocumentOpenMode.Import);
                    int pageCount = input.PageCount;
                    if (pageCount <= 0)
                        throw new PdfSplitException(Loc.T(Txt.SplitUnreadable, fileName));

                    List<PdfPageRange> ranges = ResolveRanges(pageCount, options);
                    int chunkCount = ranges.Count;
                    string stem = SafeStem(Path.GetFileNameWithoutExtension(file));
                    string fileFolder = ResolveFileFolder(outputFolder, stem);
                    Directory.CreateDirectory(fileFolder);

                    for (int chunk = 0; chunk < chunkCount; chunk++)
                    {
                        if (token.IsCancellationRequested)
                        {
                            cancelled = true;
                            break;
                        }

                        int start = ranges[chunk].Start;
                        int end = ranges[chunk].End ?? pageCount;
                        string outputPath = BuildUniquePath(
                            fileFolder, BuildChunkName(stem, start, end, pageCount), usedNames);

                        using (var output = new PdfDocument())
                        {
                            output.Info.Title = Path.GetFileNameWithoutExtension(file);
                            for (int page = start; page <= end; page++)
                                output.AddPage(input.Pages[page - 1]);

                            using var stream = new FileStream(
                                outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
                            output.Save(stream, false);
                        }

                        outputs.Add(outputPath);
                        outputCount++;
                        progress?.Report(new PdfSplitProgress(
                            fileIndex, files.Count, fileName, chunk + 1, chunkCount,
                            PercentFor(fileIndex, files.Count, chunk + 1, chunkCount)));
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                results.Add(new PdfSplitFileResult(file, outputs, error));
                if (cancelled) break;
            }

            stopwatch.Stop();
            int failed = results.Count(result => result.Error != null);
            return new PdfSplitResult(results, outputCount, failed, cancelled, stopwatch.Elapsed);
        }

        /// <summary>解析自定义页码；支持 1-10、单页 5、开放区间 20-X（X 为末页）、20-，逗号/分号/顿号分隔。</summary>
        public static bool TryParseCustomRanges(string? text, out List<PdfPageRange> ranges)
        {
            var parsed = new List<PdfPageRange>();
            ranges = parsed;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string normalized = text
                .Replace('，', ',').Replace('；', ',')
                .Replace(';', ',').Replace('、', ',')
                .Replace('–', '-').Replace('—', '-');

            foreach (string part in normalized.Split(
                         new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string token = part.Trim();
                if (token.Length == 0) continue;

                int dash = token.IndexOf('-');
                int start;
                int? end;
                if (dash < 0)
                {
                    if (!TryParsePageNumber(token, out start)) return false;
                    end = start;
                }
                else
                {
                    string left = token[..dash].Trim();
                    string right = token[(dash + 1)..].Trim();
                    if (!TryParsePageNumber(left, out start)) return false;

                    if (right.Length == 0 || IsLastPageMark(right))
                    {
                        end = null;
                    }
                    else
                    {
                        if (!TryParsePageNumber(right, out int parsedEnd)) return false;
                        end = parsedEnd;
                    }

                    if (end.HasValue && end.Value < start) return false;
                }

                if (start < 1 || start > MaxPageNumber) return false;
                if (end.HasValue && (end.Value < 1 || end.Value > MaxPageNumber)) return false;

                parsed.Add(new PdfPageRange(start, end));
                if (parsed.Count > MaxRangesPerFile) return false;
            }

            return parsed.Count > 0;
        }

        private static bool TryParsePageNumber(string text, out int value) =>
            int.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out value);

        private static bool IsLastPageMark(string text) =>
            text.Equals("X", StringComparison.OrdinalIgnoreCase) ||
            text == "末" || text == "末页" ||
            text.Equals("end", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("last", StringComparison.OrdinalIgnoreCase);

        /// <summary>把拆分方式换算成当前 PDF 的实际页码区间；超出末页的区间会被裁剪或跳过。</summary>
        private static List<PdfPageRange> ResolveRanges(int pageCount, PdfSplitOptions options)
        {
            if (options.Mode == PdfSplitMode.EveryPage)
            {
                var pages = new List<PdfPageRange>(pageCount);
                for (int page = 1; page <= pageCount; page++)
                    pages.Add(new PdfPageRange(page, page));
                return pages;
            }

            if (options.Mode == PdfSplitMode.EveryNPages)
            {
                int pagesPerFile = options.ResolvePagesPerFile();
                int count = (pageCount + pagesPerFile - 1) / pagesPerFile;
                var chunks = new List<PdfPageRange>(count);
                for (int chunk = 0; chunk < count; chunk++)
                {
                    int start = chunk * pagesPerFile + 1;
                    chunks.Add(new PdfPageRange(start, Math.Min(start + pagesPerFile - 1, pageCount)));
                }
                return chunks;
            }

            if (!TryParseCustomRanges(options.CustomRanges, out List<PdfPageRange> parsed))
                throw new PdfSplitException(Loc.T(Txt.SplitBadRanges));

            var resolved = new List<PdfPageRange>(parsed.Count);
            foreach (PdfPageRange range in parsed)
            {
                if (range.Start > pageCount) continue;
                int end = Math.Min(range.End ?? pageCount, pageCount);
                resolved.Add(new PdfPageRange(range.Start, end));
            }

            if (resolved.Count == 0)
                throw new PdfSplitException(Loc.T(Txt.SplitRangesBeyond));
            return resolved;
        }

        /// <summary>按页数计算将生成的拆分文件数。</summary>
        public static int CountOutputs(int pageCount, PdfSplitOptions options)
        {
            if (pageCount <= 0) return 0;
            options ??= new PdfSplitOptions();

            if (options.Mode == PdfSplitMode.CustomRanges)
            {
                if (!TryParseCustomRanges(options.CustomRanges, out List<PdfPageRange> parsed))
                    return 0;
                return parsed.Count(range => range.Start <= pageCount);
            }

            int pagesPerFile = options.ResolvePagesPerFile();
            return (pageCount + pagesPerFile - 1) / pagesPerFile;
        }

        /// <summary>拆分后的页码标签，例如 p001 或 p001-005。</summary>
        public static string PageLabel(int start, int end, int totalPages)
        {
            int digits = Math.Max(3, Math.Max(1, totalPages).ToString().Length);
            string first = start.ToString("D" + digits);
            return end <= start ? "p" + first : $"p{first}-{end.ToString("D" + digits)}";
        }

        public static string SafeStem(string? name)
        {
            string stem = (name ?? string.Empty).Trim();
            foreach (char invalid in Path.GetInvalidFileNameChars())
                stem = stem.Replace(invalid, '_');
            return stem.Length == 0 ? Loc.T(Txt.DefaultDocName) : stem;
        }

        private static string BuildChunkName(string stem, int start, int end, int totalPages) =>
            $"{stem}_{PageLabel(start, end, totalPages)}";

        /// <summary>每次拆分都新建独立子文件夹；重名时依次追加 -1、-2。</summary>
        private static string ResolveFileFolder(string root, string stem)
        {
            string candidate = Path.Combine(root, stem);
            int index = 1;
            while (Directory.Exists(candidate) || File.Exists(candidate))
                candidate = Path.Combine(root, $"{stem}-{index++}");
            return candidate;
        }

        private static string BuildUniquePath(
            string folder, string baseName, HashSet<string> usedNames)
        {
            string candidate = Path.Combine(folder, baseName + ".pdf");
            int index = 2;
            while (File.Exists(candidate) || !usedNames.Add(candidate))
                candidate = Path.Combine(folder, $"{baseName} ({index++}).pdf");
            return candidate;
        }

        private static int PercentFor(int fileIndex, int fileCount, int chunk, int chunkCount)
        {
            if (fileCount <= 0) return 0;
            double value = (fileIndex + (double)chunk / Math.Max(1, chunkCount)) / fileCount * 100d;
            return Math.Clamp((int)Math.Round(value), 0, 100);
        }
    }
}

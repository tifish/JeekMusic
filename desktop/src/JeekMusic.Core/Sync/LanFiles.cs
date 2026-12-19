using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using JeekMusic.Core.Text;
using JeekTools.Sync;
using Microsoft.Win32.SafeHandles;

namespace JeekMusic.Core.Sync;

/// <summary>Read-only source boundary. No request ever supplies an absolute filesystem path.</summary>
public static partial class LanFiles
{
    public sealed record Budget(int Files = 100_000, long Bytes = 500L * 1024 * 1024 * 1024, int Visited = 250_000, long Memory = 64L * 1024 * 1024);
    public sealed record Entry(string Path, long Size, long ModifiedNs, string Hash, IReadOnlyList<string>? Dependencies = null);
    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    { ".mp3", ".flac", ".m4a", ".mp4", ".aac", ".ogg", ".oga", ".opus", ".wav", ".aif", ".aiff", ".ape", ".wma", ".tak", ".wv", ".mpc", ".mka", ".amr", ".cue", ".lrc", ".jpg", ".jpeg", ".png", ".webp" };
    static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".mp3", ".flac", ".m4a", ".mp4", ".aac", ".ogg", ".oga", ".opus", ".wav", ".aif", ".aiff", ".ape", ".wma", ".tak", ".wv", ".mpc", ".mka", ".amr" };
    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp" };
    static readonly HashSet<string> CoverStems = new(StringComparer.OrdinalIgnoreCase) { "cover", "folder", "front", "albumart", "album" };

    /// <summary>解析 CUE 声明的音频依赖：精确路径优先，缺失时按 CUE-5 匹配同目录同名唯一受支持音频（如 .wav → .flac）。</summary>
    public static string ResolveCueDependency(string root, string declaredRelative)
    {
        var validatedRoot = ValidateRoot(root);
        return ResolveCueDependencyUnderValidatedRoot(validatedRoot, declaredRelative);
    }

    static string ResolveCueDependencyUnderValidatedRoot(string validatedRoot, string declaredRelative)
    {
        var normalized = Relative(declaredRelative);
        try
        {
            var exact = ResolveUnderValidatedRoot(validatedRoot, normalized);
            var exactExt = System.IO.Path.GetExtension(exact).ToLowerInvariant();
            if (File.Exists(exact) && AudioExtensions.Contains(exactExt)) return normalized;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // Fall through to CUE-5 same-stem check.
        }
        var dirRel = normalized.Contains('/') ? normalized[..normalized.LastIndexOf('/')] : "";
        var dirFull = ResolveUnderValidatedRoot(validatedRoot, dirRel, allowRoot: true);
        if (!Directory.Exists(dirFull)) throw new IOException("CUE audio dependency unavailable");
        var stem = System.IO.Path.GetFileNameWithoutExtension(normalized);
        var matches = new List<string>();
        foreach (var entry in new DirectoryInfo(dirFull).EnumerateFiles())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (!AudioExtensions.Contains(entry.Extension)) continue;
            if (!System.IO.Path.GetFileNameWithoutExtension(entry.Name).Equals(stem, StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = Join(dirRel, entry.Name);
            Relative(candidate);
            ResolveUnderValidatedRoot(validatedRoot, candidate);
            matches.Add(candidate);
        }
        if (matches.Count == 1) return matches[0];
        throw new IOException("CUE audio dependency unavailable");
    }

    public static string Relative(string value, bool allowRoot = false)
    {
        if (value == "" && allowRoot) return value;
        if (value.Length > 2048 || value.Contains('\\') || value.StartsWith('/') || value.Contains(':')) throw new IOException("Unsafe relative path");
        foreach (var part in value.Split('/'))
            if (part.Length == 0 || part is "." or ".." || part.StartsWith('.') || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < 32 || "<>\"|?*".Contains(c)) ||
                Reserved().IsMatch(part)) throw new IOException("Unsafe path component");
        return value;
    }

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])($|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reserved();
    [GeneratedRegex("^\\s*FILE\\s+(?:\"([^\"]+)\"|(\\S+))\\s+\\S+\\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CueFile();

    static string ValidateRoot(string root)
    {
        root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(root));
        // Check ancestors too: an explicitly selected root inside a junction is still an escape.
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse-point roots are not shared");
        return root;
    }

    static string ResolveUnderValidatedRoot(string validatedRoot, string relative, bool allowRoot = false)
    {
        Relative(relative, allowRoot);
        var path = validatedRoot;
        foreach (var part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path = System.IO.Path.Combine(path, part);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Links are not shared");
        }
        return path;
    }

    public static string Resolve(string root, string relative, bool allowRoot = false) =>
        ResolveUnderValidatedRoot(ValidateRoot(root), relative, allowRoot);

    public static IReadOnlyList<string> Directories(string root, string relative, CancellationToken cancel = default)
    {
        var path = Resolve(root, relative, true);
        var ignore = StIgnoreMatcher.LoadFromDirectory(root, defaultCaseInsensitive: OperatingSystem.IsWindows());
        var allNames = new List<string>();
        var validNames = new List<string>();
        var visited = 0;
        foreach (var child in new DirectoryInfo(path).EnumerateDirectories())
        {
            cancel.ThrowIfCancellationRequested();
            if (++visited > 100_000) throw new IOException("Directory budget exceeded; use smaller folders");
            var name = child.Name;
            if (name.StartsWith('.')) continue;
            var joined = Join(relative, name);
            if (ignore.IsIgnored(joined, isDirectory: true)) continue;
            allNames.Add(name);
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            try
            {
                Relative(joined);
                validNames.Add(name);
            }
            catch (IOException) { }
        }
        CheckCollisions(allNames);
        validNames.Sort(StringComparer.OrdinalIgnoreCase);
        return validNames.ToArray();
    }

    public static string Join(string directory, string name) => directory.Length == 0 ? name : directory + "/" + name;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    public static FileStream OpenRead(string root, string relative)
    {
        var path = Resolve(root, relative);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var buffer = new StringBuilder(32768);
                var count = GetFinalPathNameByHandleW(stream.SafeFileHandle, buffer, (uint)buffer.Capacity, 0);
                var actual = buffer.ToString();
                if (actual.StartsWith(@"\\?\UNC\")) actual = @"\\" + actual[8..];
                else if (actual.StartsWith(@"\\?\")) actual = actual[4..];
                if (count == 0 || count >= buffer.Capacity || !actual.Equals(System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Opened source handle escaped its shared path");
            }
            Resolve(root, relative); // Recheck links after opening; the handle then excludes delete/rename.
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
    static string NormalizeFormCFast(string value)
    {
        for (var i = 0; i < value.Length; i++)
            if (value[i] >= 0x80) return value.Normalize(NormalizationForm.FormC);
        return value;
    }

    public static void CheckCollisions(IEnumerable<string> paths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
            if (!seen.Add(NormalizeFormCFast(p)))
                throw new IOException("Case or Unicode path collision");
    }

    public static async Task<IReadOnlyList<Entry>> Manifest(string root, IEnumerable<string> selection, CancellationToken cancel = default, Budget? budget = null, bool metadataOnly = true, string? cueCacheDirectory = null)
    {
        budget ??= new();
        var validatedRoot = ValidateRoot(root); // An unavailable or junction root must never become an empty snapshot.
        var ignore = StIgnoreMatcher.LoadFromDirectory(validatedRoot, defaultCaseInsensitive: OperatingSystem.IsWindows());
        long workMemory = 0;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var observedStats = new Dictionary<string, (long Size, long Ticks)>(StringComparer.Ordinal);
        var dependencies = new Dictionary<string, List<string>>();
        int visited = 0, dependencyCount = 0;
        var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string path)
        {
            cancel.ThrowIfCancellationRequested();
            if (paths.Add(path)) workMemory += 192L + path.Length * 2L;
            if (workMemory > budget.Memory) throw new IOException("Manifest memory budget exceeded; choose smaller folders");
            if (paths.Count > budget.Files) throw new IOException("Selection exceeds 100000 files; choose smaller folders");
        }
        void Walk(string relative, string fullDir, int depth = 0)
        {
            cancel.ThrowIfCancellationRequested();
            if (depth > 64) throw new IOException("Directory depth exceeded");
            if (!walked.Add(relative)) return;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in new DirectoryInfo(fullDir).EnumerateFileSystemInfos())
            {
                cancel.ThrowIfCancellationRequested();
                if (++visited > budget.Visited) throw new IOException("Enumeration budget exceeded; choose smaller folders");
                var name = entry.Name;
                if (name.StartsWith('.')) continue;
                if (!names.Add(NormalizeFormCFast(name))) throw new IOException("Case or Unicode path collision");
                var rel = Join(relative, name);
                var attrs = entry.Attributes;
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                var isDir = (attrs & FileAttributes.Directory) != 0;
                if (ignore.IsIgnored(rel, isDirectory: isDir)) continue;
                Relative(rel);
                if (isDir) Walk(rel, entry.FullName, depth + 1);
                else if (entry is FileInfo fi && Extensions.Contains(fi.Extension))
                {
                    Add(rel);
                    observedStats[rel] = (fi.Length, fi.LastWriteTimeUtc.Ticks);
                }
            }
        }
        foreach (var selected in selection.Distinct())
        {
            var path = Relative(selected, true);
            string selectedFull;
            try { selectedFull = ResolveUnderValidatedRoot(validatedRoot, path, true); }
            catch (Exception e) when (path.Length > 0 && e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            Walk(path, selectedFull);
        }
        // CUE dependencies may be outside the selected subdirectory, but never outside its root.
        foreach (var cue in paths.Where(p => (!metadataOnly || cueCacheDirectory != null) && p.EndsWith(".cue", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            var required = new List<string>(); dependencies[cue] = required;
            var full = ResolveUnderValidatedRoot(validatedRoot, cue);
            var cueLength = observedStats.TryGetValue(cue, out var cueStat) ? cueStat.Size : new FileInfo(full).Length;
            if (cueLength > 2_000_000) throw new IOException("CUE too large");
            string text;
            if (cueCacheDirectory != null) text = await LanCueMetadataCache.Text(cueCacheDirectory, validatedRoot, cue, cancel);
            else
            {
                using var cueStream = OpenRead(validatedRoot, cue);
                using var cueBuffer = new MemoryStream();
                await cueStream.CopyToAsync(cueBuffer, cancel);
                if (cueBuffer.Length > 2_000_000) throw new IOException("CUE too large");
                Interlocked.Add(ref FileMetadata.SidecarParseBytes, cueBuffer.Length);
                text = CharsetDetector.DecodeStrictOrNull(cueBuffer.ToArray()) ?? throw new IOException("CUE encoding cannot be safely resolved; convert to UTF-8");
            }
            if (text.StartsWith('\uFEFF')) text = text[1..];
            if (text.Contains('\0') || text.Contains('\uFFFD')) throw new IOException("CUE encoding cannot be safely resolved; convert to UTF-8");
            if (Regex.Matches(text, @"^\s*FILE\b", RegexOptions.IgnoreCase | RegexOptions.Multiline).Count != CueFile().Matches(text).Count)
                throw new IOException("Malformed CUE FILE declaration");
            var cueModel = JeekMusic.Core.Library.CueParser.Parse(text);
            foreach (Match m in CueFile().Matches(text))
            {
                var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                name = name.Replace('\\', '/');
                if (name.StartsWith('/') || name.Contains(':')) throw new IOException("Rooted CUE FILE path");
                var dependency = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(full)!, name));
                var declaredDep = System.IO.Path.GetRelativePath(validatedRoot, dependency).Replace('\\', '/');
                // Dot segments are permitted only after normalization proves they remain inside this root.
                var dep = ResolveCueDependencyUnderValidatedRoot(validatedRoot, declaredDep);
                var audio = ResolveUnderValidatedRoot(validatedRoot, dep);
                Add(dep);
                if (++dependencyCount > 100_000 || required.Count >= 1000 || (workMemory += 32L) > budget.Memory) throw new IOException("CUE dependency budget exceeded");
                required.Add(dep);
                var directory = System.IO.Path.GetDirectoryName(dep)?.Replace('\\', '/') ?? "";
                var stem = System.IO.Path.GetFileNameWithoutExtension(audio);
                var lyricNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { stem + ".lrc" };
                foreach (var track in cueModel.Files.SelectMany(f => f.Tracks).Where(t => t.Title != null))
                {
                    var title = Regex.Replace(track.Title!, "[\\\\/:*?\"<>|]", "_").Trim();
                    lyricNames.Add(title + ".lrc"); lyricNames.Add($"{track.Number:00}. {title}.lrc");
                }
                foreach (var sidecar in new DirectoryInfo(System.IO.Path.GetDirectoryName(audio)!).EnumerateFiles())
                {
                    cancel.ThrowIfCancellationRequested(); if (++visited > budget.Visited) throw new IOException("Enumeration budget exceeded");
                    var sidecarName = sidecar.Name;
                    var sidecarStem = System.IO.Path.GetFileNameWithoutExtension(sidecarName);
                    if (lyricNames.Contains(sidecarName) ||
                        ImageExtensions.Contains(sidecar.Extension) &&
                        (sidecarStem.Equals(stem, StringComparison.OrdinalIgnoreCase) || CoverStems.Contains(sidecarStem)))
                    {
                        var relative = Join(directory, sidecarName);
                        ResolveUnderValidatedRoot(validatedRoot, relative);
                        Add(relative);
                        observedStats[relative] = (sidecar.Length, sidecar.LastWriteTimeUtc.Ticks);
                        if (++dependencyCount > 100_000 || required.Count >= 1000 || (workMemory += 32L) > budget.Memory) throw new IOException("CUE dependency budget exceeded");
                        required.Add(relative);
                    }
                }
            }
        }
        CheckCollisions(paths);
        if (paths.Count > budget.Files) throw new IOException("Selection exceeds 100000 files; choose smaller folders");
        long bytes = 0;
        var sortedPaths = paths.ToArray();
        Array.Sort(sortedPaths, StringComparer.Ordinal);
        var entries = new List<Entry>(sortedPaths.Length);
        foreach (var path in sortedPaths)
        {
            cancel.ThrowIfCancellationRequested();
            long size, ticks;
            if (observedStats.TryGetValue(path, out var stat))
            {
                (size, ticks) = stat;
            }
            else
            {
                var full = ResolveUnderValidatedRoot(validatedRoot, path);
                var info = new FileInfo(full);
                size = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
            }
            bytes = checked(bytes + size);
            if (bytes > budget.Bytes) throw new IOException("Selection exceeds 500 GiB; choose smaller folders");
            Interlocked.Increment(ref FileMetadata.MetadataObservations);
            var hash = ""; // Compatibility field: file synchronization never calculates content hashes.
            entries.Add(new(path, size, checked((ticks - DateTime.UnixEpoch.Ticks) * 100), hash, dependencies.GetValueOrDefault(path)));
        }
        return entries;
    }
}

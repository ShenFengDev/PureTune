using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>The committed library and counts for a completed import. A skipped directory counts once.</summary>
public sealed record LocalMusicImportResult(
    IReadOnlyList<TrackItem> Tracks, int AddedCount, int DuplicateCount, int SkippedCount);

/// <summary>
/// Persistent index of original audio files. Imports never copy or modify audio. All file work runs
/// off the caller's context; one service serializes loads/imports, and only publishes committed data.
/// </summary>
public sealed class LocalMusicLibraryService
{
    private static readonly string[] Extensions = [".mp3", ".flac", ".wav", ".ogg", ".aif", ".aiff", ".mp2", ".mp1", ".ncm"];
    private static readonly HashSet<string> ExtensionSet = new(Extensions, StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private readonly string _storagePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<LibraryEntry> _entries = [];
    private bool _loaded;

    /// <summary>BASS formats, BASSFLAC, and NCM containers decoded to their embedded MP3/FLAC stream.</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } = Array.AsReadOnly(Extensions);
    public const string FileDialogFilter = "音乐文件|*.mp3;*.flac;*.wav;*.ogg;*.aif;*.aiff;*.mp2;*.mp1;*.ncm";

    /// <param name="storagePath">JSON index file path; null uses the existing application's AppData directory.</param>
    public LocalMusicLibraryService(string? storagePath = null)
    {
        _storagePath = Path.GetFullPath(storagePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CloudLitePlayer", "local_music_library.json"));
    }

    /// <summary>Returns a detached snapshot. Corrupt indexes are ignored; indexed files remain visible while offline.</summary>
    public async Task<IReadOnlyList<TrackItem>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            return Snapshot(_entries);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Imports files and/or directories, using OrdinalIgnoreCase normalized absolute paths as keys.
    /// For a user-selected folder pass includeSubdirectories: true. Reparse points are never traversed.
    /// IO errors while reading individual inputs count as skipped. Save errors propagate with the
    /// previous index and in-memory library intact; no partial import result is published.
    /// </summary>
    public async Task<LocalMusicImportResult> ImportAsync(IEnumerable<string> paths, bool includeSubdirectories,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            var import = await Task.Run(() => Collect(paths, includeSubdirectories, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (import.Added > 0)
            {
                await SaveAsync(import.Entries, cancellationToken).ConfigureAwait(false);
                // No await/cancellation point between the atomic disk commit and publishing this state.
                _entries = import.Entries;
            }
            return new(Snapshot(_entries), import.Added, import.Duplicates, import.Skipped);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stable, positive nonzero identity for the same case-insensitive Windows path, across processes.</summary>
    public static long GetStableId(string path)
    {
        var normalized = Path.GetFullPath(path).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var id = BinaryPrimitives.ReadInt64LittleEndian(hash) & long.MaxValue;
        return id == 0 ? 1 : id;
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_loaded) return;
        var entries = await Task.Run(() => ReadIndex(cancellationToken), cancellationToken).ConfigureAwait(false);
        _entries = entries;
        _loaded = true;
    }

    private List<LibraryEntry> ReadIndex(CancellationToken cancellationToken)
    {
        LibraryDocument? document;
        try
        {
            using var stream = File.OpenRead(_storagePath);
            document = JsonSerializer.Deserialize<LibraryDocument>(stream, JsonOptions);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or NotSupportedException)
        {
            return [];
        }
        if (document?.Version != 1 || document.Tracks is null) return [];
        var result = new List<LibraryEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var saved in document.Tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (saved is null || !TryNormalizeIndexedPath(saved.Path, out var path) || !seen.Add(path)) continue;
            // A disconnected drive or temporarily unavailable file must not disappear from the next
            // committed index. Validate actual bytes only for new imports; retain saved metadata here.
            result.Add(CreateEntry(path, new LocalMusicMetadata
            {
                Title = saved.Name,
                Artist = saved.Artists,
                Album = saved.Album,
                DurationMs = Math.Clamp(saved.DurationMs, 0, TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond)
            }));
        }
        return result;
    }

    private ImportBatch Collect(IEnumerable<string> inputs, bool recursive, CancellationToken cancellationToken)
    {
        var entries = new List<LibraryEntry>(_entries);
        var known = new HashSet<string>(entries.Select(e => e.Path), StringComparer.OrdinalIgnoreCase);
        var visitedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var encounteredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int added = 0, duplicates = 0, skipped = 0;
        var pending = new Stack<string>(inputs.Reverse());
        while (pending.TryPop(out var input))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path;
            FileAttributes attributes;
            try
            {
                if (string.IsNullOrWhiteSpace(input)) { skipped++; continue; }
                path = Path.GetFullPath(input);
                attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || HasLinkedAncestor(path)) { skipped++; continue; }
            }
            catch (Exception ex) when (IsPathError(ex)) { skipped++; continue; }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                path = Path.TrimEndingDirectorySeparator(path);
                if (!visitedDirectories.Add(path))
                {
                    string prefix = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
                    duplicates += encounteredFiles.Count(file => recursive
                        ? file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(Path.GetDirectoryName(file), path, StringComparison.OrdinalIgnoreCase));
                    continue;
                }
                string[] children;
                try { children = Directory.GetFileSystemEntries(path); }
                catch (Exception ex) when (IsPathError(ex)) { skipped++; continue; }
                Array.Sort(children, StringComparer.OrdinalIgnoreCase);
                for (int i = children.Length - 1; i >= 0; i--)
                {
                    if (!recursive && Directory.Exists(children[i])) { skipped++; continue; }
                    pending.Push(children[i]);
                }
                continue;
            }
            if (!ExtensionSet.Contains(Path.GetExtension(path))) { skipped++; continue; }
            if (known.Contains(path)) { encounteredFiles.Add(path); duplicates++; continue; }
            var metadata = LocalMusicMetadataReader.TryRead(path);
            if (metadata is null) { skipped++; continue; }
            known.Add(path);
            encounteredFiles.Add(path);
            entries.Add(CreateEntry(path, metadata));
            added++;
        }
        return new(entries, added, duplicates, skipped);
    }

    private static bool TryNormalizeIndexedPath(string? input, out string path)
    {
        path = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(input) || !Path.IsPathFullyQualified(input)) return false;
            path = Path.GetFullPath(input);
            if (!ExtensionSet.Contains(Path.GetExtension(path)) || HasLinkedAncestor(path)) return false;
            try
            {
                var attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true; // Retain saved entries on disconnected drives or transient IO failures.
            }
        }
        catch (Exception ex) when (IsPathError(ex)) { return false; }
    }

    private static bool HasLinkedAncestor(string path)
    {
        for (var parent = Directory.GetParent(path); parent is not null; parent = parent.Parent)
            if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    private static bool IsPathError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static LibraryEntry CreateEntry(string path, LocalMusicMetadata metadata) => new()
    {
        Path = path,
        Name = string.IsNullOrWhiteSpace(metadata.Title) ? System.IO.Path.GetFileNameWithoutExtension(path) : metadata.Title.Trim(),
        Artists = string.IsNullOrWhiteSpace(metadata.Artist) ? "未知艺术家" : metadata.Artist.Trim(),
        Album = string.IsNullOrWhiteSpace(metadata.Album) ? "未知专辑" : metadata.Album.Trim(),
        DurationMs = metadata.DurationMs
    };

    private static IReadOnlyList<TrackItem> Snapshot(IEnumerable<LibraryEntry> entries) => entries.Select((e, i) => new TrackItem
    {
        Id = GetStableId(e.Path),
        Source = MusicSource.Local,
        LocalFilePath = e.Path,
        Name = e.Name,
        Artists = e.Artists,
        PrimaryArtistName = e.Artists,
        Album = e.Album,
        DurationMs = e.DurationMs,
        Index = i + 1
    }).ToArray();

    private async Task SaveAsync(List<LibraryEntry> entries, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_storagePath)!;
        var temporary = Path.Combine(directory, $".{Path.GetFileName(_storagePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16384, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, new LibraryDocument { Tracks = entries }, JsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(_storagePath)) File.Replace(temporary, _storagePath, null);
            else File.Move(temporary, _storagePath);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed record ImportBatch(List<LibraryEntry> Entries, int Added, int Duplicates, int Skipped);
    private sealed class LibraryDocument
    {
        public int Version { get; set; } = 1;
        public List<LibraryEntry>? Tracks { get; set; }
    }
    private sealed class LibraryEntry
    {
        public string Path { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Artists { get; set; } = string.Empty;
        public string Album { get; set; } = string.Empty;
        public long DurationMs { get; set; }
    }
}

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Media.Imaging;

namespace MiniNotion;

/// <summary>
/// Manages local .md files (including subfolders) inside a single notes directory.
/// Zero temp/lock/index files. Uses ArrayPool buffers for low-allocation I/O.
/// </summary>
public sealed class NoteStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const int DefaultBufferBytes = 16 * 1024;

    public string NotesDirectory { get; }

    public NoteStore(string? directory = null)
    {
        NotesDirectory = directory ?? Path.Combine(AppContext.BaseDirectory, "notes");
        Directory.CreateDirectory(NotesDirectory);
    }

    public List<string> ListTitles(ReadOnlySpan<char> filter = default, bool searchBody = true)
    {
        var titles = new List<string>();
        foreach (string path in Directory.EnumerateFiles(NotesDirectory, "*.md", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(NotesDirectory, path);
            if (rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                rel = rel[..^3];
            rel = rel.Replace('\\', '/');

            if (filter.IsEmpty || rel.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                titles.Add(rel);
            }
            else if (searchBody && FileContains(path, filter))
            {
                titles.Add(rel);
            }
        }
        titles.Sort(StringComparer.OrdinalIgnoreCase);
        return titles;
    }

    private static bool FileContains(string path, ReadOnlySpan<char> query)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
            if (fs.Length == 0 || fs.Length > 2 * 1024 * 1024) return false;
            int byteCount = (int)fs.Length;
            byte[] byteBuf = ArrayPool<byte>.Shared.Rent(byteCount);
            char[] charBuf = ArrayPool<char>.Shared.Rent(Utf8NoBom.GetMaxCharCount(byteCount));
            try
            {
                int total = 0;
                while (total < byteCount)
                {
                    int read = fs.Read(byteBuf.AsSpan(total, byteCount - total));
                    if (read == 0) break;
                    total += read;
                }
                int chars = Utf8NoBom.GetChars(byteBuf.AsSpan(0, total), charBuf.AsSpan());
                return ((ReadOnlySpan<char>)charBuf.AsSpan(0, chars)).Contains(query, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(byteBuf);
                ArrayPool<char>.Shared.Return(charBuf);
            }
        }
        catch { return false; }
    }

    public string GetPath(string title)
    {
        string safe = SanitizeRelativeTitle(title);
        return Path.Combine(NotesDirectory, safe.Replace('/', Path.DirectorySeparatorChar) + ".md");
    }

    public bool Exists(string title) => File.Exists(GetPath(title));

    public string Load(string title)
    {
        string path = GetPath(title);
        if (!File.Exists(path)) return string.Empty;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
        if (fs.Length == 0) return string.Empty;

        int byteCount = (int)fs.Length;
        byte[] byteBuf = ArrayPool<byte>.Shared.Rent(byteCount);
        char[] charBuf = ArrayPool<char>.Shared.Rent(Utf8NoBom.GetMaxCharCount(byteCount));
        try
        {
            int total = 0;
            while (total < byteCount)
            {
                int read = fs.Read(byteBuf.AsSpan(total, byteCount - total));
                if (read == 0) break;
                total += read;
            }
            int charCount = Utf8NoBom.GetChars(byteBuf.AsSpan(0, total), charBuf.AsSpan());
            return new string(charBuf.AsSpan(0, charCount));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(byteBuf);
            ArrayPool<char>.Shared.Return(charBuf);
        }
    }

    public void Save(string title, ReadOnlySpan<char> content)
    {
        string path = GetPath(title);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        int maxBytes = Utf8NoBom.GetMaxByteCount(content.Length);
        byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(DefaultBufferBytes, maxBytes));
        try
        {
            int written = Utf8NoBom.GetBytes(content, buf.AsSpan());
            using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, bufferSize: 0);
            fs.SetLength(0);
            fs.Write(buf.AsSpan(0, written));
            fs.Flush();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public string Rename(string oldTitle, string newTitle)
    {
        string clean = SanitizeRelativeTitle(newTitle);
        string oldPath = GetPath(oldTitle);
        string newPath = GetPath(clean);

        if (string.Equals(oldPath, newPath, StringComparison.Ordinal) || !File.Exists(oldPath) || File.Exists(newPath))
            return string.Equals(oldPath, newPath, StringComparison.Ordinal) ? clean : oldTitle;

        string? dir = Path.GetDirectoryName(newPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.Move(oldPath, newPath);
        return clean;
    }

    public List<string> ListFolders()
    {
        var folders = new List<string>();
        foreach (string dir in Directory.EnumerateDirectories(NotesDirectory, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(NotesDirectory, dir).Replace('\\', '/');
            if (rel.Equals("assets", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                continue;
            folders.Add(rel);
        }
        folders.Sort(StringComparer.OrdinalIgnoreCase);
        return folders;
    }

    public string CreateFolder(string name)
    {
        string clean = SanitizeRelativeTitle(name);
        Directory.CreateDirectory(Path.Combine(NotesDirectory, clean.Replace('/', Path.DirectorySeparatorChar)));
        return clean;
    }

    public string MoveToFolder(string title, string targetFolder)
    {
        int slash = title.LastIndexOf('/');
        string fileName = slash >= 0 ? title[(slash + 1)..] : title;
        string dest = string.IsNullOrEmpty(targetFolder) ? fileName : $"{targetFolder}/{fileName}";
        return Rename(title, dest);
    }

    public void Delete(string title)
    {
        string path = GetPath(title);
        if (File.Exists(path)) File.Delete(path);
    }

    public void DeleteFolder(string folderRel)
    {
        string clean = SanitizeRelativeTitle(folderRel);
        string path = Path.Combine(NotesDirectory, clean.Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    public string RenameFolder(string oldRel, string newName)
    {
        int slash = oldRel.LastIndexOf('/');
        string parent = slash >= 0 ? oldRel[..slash] : string.Empty;
        string cleanName = SanitizeRelativeTitle(newName).Replace('/', '_');
        string newRel = string.IsNullOrEmpty(parent) ? cleanName : $"{parent}/{cleanName}";

        string oldPath = Path.Combine(NotesDirectory, oldRel.Replace('/', Path.DirectorySeparatorChar));
        string newPath = Path.Combine(NotesDirectory, newRel.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(oldPath) || Directory.Exists(newPath) ||
            string.Equals(oldPath, newPath, StringComparison.Ordinal))
            return oldRel;

        Directory.Move(oldPath, newPath);
        return newRel;
    }

    public string SaveImage(BitmapSource image)
    {
        string assetsDir = Path.Combine(NotesDirectory, "assets");
        Directory.CreateDirectory(assetsDir);
        string fileName = $"img_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
        string fullPath = Path.Combine(assetsDir, fileName);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
        return $"assets/{fileName}";
    }

    public string CreateUniqueTitle(string baseTitle = "새 페이지")
    {
        if (!Exists(baseTitle)) return baseTitle;
        for (int i = 2; i < 10_000; i++)
        {
            string candidate = $"{baseTitle} {i}";
            if (!Exists(candidate)) return candidate;
        }
        return $"{baseTitle} {Guid.NewGuid():N}";
    }

    public static string SanitizeRelativeTitle(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "제목 없음";
        ReadOnlySpan<char> invalid = Path.GetInvalidFileNameChars();
        string[] parts = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return "제목 없음";

        Span<char> stackBuf = stackalloc char[256];
        for (int p = 0; p < parts.Length; p++)
        {
            ReadOnlySpan<char> seg = parts[p].AsSpan();
            Span<char> buf = seg.Length <= stackBuf.Length ? stackBuf : new char[seg.Length];
            int len = 0;
            foreach (char c in seg) buf[len++] = invalid.Contains(c) ? '_' : c;
            ReadOnlySpan<char> cleaned = buf[..len].TrimEnd('.');
            parts[p] = cleaned.IsEmpty || cleaned.SequenceEqual("..") ? "_" : cleaned.ToString();
        }
        return string.Join('/', parts);
    }
}

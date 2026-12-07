using System.Runtime.InteropServices;
using System.Text;

namespace Enigma;

public sealed class FormField
{
    internal FormField(string name, string value)
    {
        Name = name;
        Value = value;
    }

    public string Name { get; }

    public string Value { get; }
}

/// <summary>
/// A file part of a multipart body. <see cref="Data"/> points into the request buffer, so save or copy it
/// before your handler finishes.
/// </summary>
public sealed class UploadedFile
{
    internal UploadedFile(string name, string fileName, string contentType, ReadOnlyMemory<byte> data, IReadOnlyDictionary<string, string> headers)
    {
        Name = name;
        FileName = fileName;
        ContentType = contentType;
        Data = data;
        Headers = headers;
    }

    /// <summary>The form field name.</summary>
    public string Name { get; }

    /// <summary>The file name the client sent. Never trust it as a path; see <see cref="SafeFileName"/>.</summary>
    public string FileName { get; }

    /// <summary>The file name with any directory part and control characters removed.</summary>
    public string SafeFileName
    {
        get
        {
            string n = FileName.Replace('\\', '/');
            n = n[(n.LastIndexOf('/') + 1)..];
            var sb = new StringBuilder(n.Length);
            foreach (char c in n)
            {
                if (!char.IsControl(c))
                {
                    sb.Append(c);
                }
            }

            string s = sb.ToString().Trim().TrimStart('.');
            return s.Length == 0 ? "upload" : s;
        }
    }

    public string ContentType { get; }

    public ReadOnlyMemory<byte> Data { get; }

    public long Length => Data.Length;

    public IReadOnlyDictionary<string, string> Headers { get; }

    public byte[] ToArray() => Data.ToArray();

    public string ReadText() => Encoding.UTF8.GetString(Data.Span);

    public Stream OpenRead() =>
        MemoryMarshal.TryGetArray(Data, out ArraySegment<byte> seg)
            ? new MemoryStream(seg.Array!, seg.Offset, seg.Count, writable: false)
            : new MemoryStream(Data.ToArray(), writable: false);

    /// <summary>Writes the file to disk asynchronously.</summary>
    public async Task SaveToAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await fs.WriteAsync(Data, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class FormData
{
    internal readonly List<FormField> FieldList = [];
    internal readonly List<UploadedFile> FileList = [];

    public IReadOnlyList<FormField> Fields => FieldList;

    public IReadOnlyList<UploadedFile> Files => FileList;

    /// <summary>The first field called <paramref name="name"/>, or null.</summary>
    public string? this[string name]
    {
        get
        {
            foreach (FormField f in FieldList)
            {
                if (f.Name == name)
                {
                    return f.Value;
                }
            }

            return null;
        }
    }

    public string[] GetAll(string name) => [.. FieldList.Where(f => f.Name == name).Select(f => f.Value)];

    public UploadedFile? File(string name) => FileList.FirstOrDefault(f => f.Name == name);

    public IEnumerable<UploadedFile> FilesNamed(string name) => FileList.Where(f => f.Name == name);
}

using System.Text.Json;

namespace Clocktail.Domain.Lab;

/// <summary>Small, bounded, per-card diagnostic records. These are not crashes or approvals. A
/// failed save must never turn a measured pass into a GPU fault or suppress a real fault.</summary>
public static class VfEvidenceLog
{
    public const int Keep = 30;
    private const string Prefix = "vf-run-";
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static (string? Path, string? Error) Save(string lab, object evidence)
    {
        string? path = null;
        try
        {
            var directory = Directory.CreateDirectory(System.IO.Path.Combine(lab, "vf-evidence"));
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return (null, "the evidence directory is redirected");
            string name = System.IO.Path.Combine(directory.FullName, $"{Prefix}{Guid.NewGuid():N}.json");
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(evidence, Options);
            using (var output = new FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(data);
            path = name;
            // Only files created by this recorder, never other files beside them.
            foreach (var old in directory.EnumerateFiles(Prefix + "*.json")
                .Where(f => f.Name.StartsWith(Prefix, StringComparison.Ordinal) &&
                    Guid.TryParseExact(System.IO.Path.GetFileNameWithoutExtension(f.Name)[Prefix.Length..], "N", out _) &&
                    !StringComparer.OrdinalIgnoreCase.Equals(f.FullName, path))
                .OrderByDescending(f => f.LastWriteTimeUtc).Skip(Keep - 1))
                old.Delete();
            return (path, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            return (path, e.Message);
        }
    }
}

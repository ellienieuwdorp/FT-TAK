using FrostTak.Application.Options;

namespace FrostTak.Api;

/// <summary>
/// Per-gateway rolling log file (<c>{DataDir}/gateways/logs/{id}.log</c>) fed by
/// the daemon's periodic log-push and tailed by the admin "gateway logs" viewer.
/// Capped so a chatty gateway can't fill the disk — only the newest bytes are
/// kept, the same shape the Map Studio build log viewer reads.
/// </summary>
public static class GatewayLogStore
{
    /// <summary>Newest bytes kept per gateway (the tail the viewer shows).</summary>
    private const long MaxBytes = 512 * 1024;

    private static string Dir(FtTakOptions options) => Path.Combine(options.DataDir, "gateways", "logs");

    private static string? FileFor(FtTakOptions options, string id)
    {
        var safe = Path.GetFileName(id);
        if (safe.Length == 0 || safe.Contains(".."))
        {
            return null;
        }

        return Path.Combine(Dir(options), safe + ".log");
    }

    /// <summary>
    /// Append pushed log text, trimming the file back to the newest
    /// <see cref="MaxBytes"/> once it grows past twice that (amortised rewrite).
    /// </summary>
    public static void Append(FtTakOptions options, string id, string text)
    {
        var file = FileFor(options, id);
        if (file is null || string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Dir(options));
            File.AppendAllText(file, text);

            if (new FileInfo(file).Length > MaxBytes * 2)
            {
                var bytes = File.ReadAllBytes(file);
                var keep = bytes[(int)(bytes.Length - MaxBytes)..];
                var tmp = file + ".tmp" + Guid.NewGuid().ToString("N")[..8];
                File.WriteAllBytes(tmp, keep);
                File.Move(tmp, file, overwrite: true);
            }
        }
        catch (IOException)
        {
            // best-effort — a dropped line beats throwing on the ingest path
        }
    }

    /// <summary>The tail of a gateway's log (newest <see cref="MaxBytes"/>).</summary>
    public static (string Log, bool Exists, long Bytes, bool Truncated) ReadTail(FtTakOptions options, string id)
    {
        var file = FileFor(options, id);
        if (file is null || !File.Exists(file))
        {
            return ("", false, 0, false);
        }

        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var total = fs.Length;
            if (total > MaxBytes)
            {
                fs.Seek(-MaxBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(fs);
            return (reader.ReadToEnd(), true, total, total > MaxBytes);
        }
        catch (IOException)
        {
            return ("", true, 0, false);
        }
    }
}

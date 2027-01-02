using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>Downloads one release file and gives it its final name only once it matches the release.</summary>
internal static class UpdateDownload
{
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);
    // downloads take as long as they need; StallTimeout catches dead connections
    internal static readonly HttpClient Client = new() { Timeout = Timeout.InfiniteTimeSpan };

    // a fixed name lets a later download reuse whatever a crash left behind
    internal static string PartialPath(string target) =>
        Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.update");

    // unixMode applies to the new file outside Windows
    internal static async Task SaveAsync(HttpClient http, UpdateAsset asset, string target, UnixFileMode? unixMode,
        IProgress<double>? progress, CancellationToken cancellation)
    {
        // another window or an earlier session may have finished this update already
        if (await IsSavedAsync(asset, target, cancellation)) return;

        var partial = PartialPath(target);
        // the open handle keeps other playroom windows out until the file has its final name,
        // and Windows only renames an open file that shares deletion
        await using var file = new FileStream(partial, FileMode.Create, FileAccess.Write,
            OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);
        try
        {
            await DownloadAsync(http, asset, file, progress, cancellation);
            if (!OperatingSystem.IsWindows() && unixMode is { } mode) File.SetUnixFileMode(file.SafeFileHandle, mode);
            file.Flush(flushToDisk: true);
            cancellation.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite: true);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
    }

    private static async Task<bool> IsSavedAsync(UpdateAsset asset, string target, CancellationToken cancellation)
    {
        if (!File.Exists(target)) return false;
        await using var current = File.OpenRead(target);
        return current.Length == asset.Size && Matches(asset, await SHA256.HashDataAsync(current, cancellation));
    }

    private static bool Matches(UpdateAsset asset, byte[] hash) =>
        Convert.ToHexString(hash).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase);

    private static async Task DownloadAsync(HttpClient http, UpdateAsset asset, Stream output, IProgress<double>? progress,
        CancellationToken cancellation)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, asset.Url);
            request.Headers.TryAddWithoutValidation("User-Agent", "playroom");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(stall.Token);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long total = 0;
            var reported = -1L;
            int read;
            while ((read = await input.ReadAsync(buffer, stall.Token)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                total += read;
                if (total > asset.Size) break;
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
                var percent = total * 100 / asset.Size;
                if (percent == reported) continue;
                reported = percent;
                progress?.Report(percent);
            }

            if (total != asset.Size || !Matches(asset, hash.GetHashAndReset()))
                throw new InvalidDataException("The downloaded update does not match the release.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("The update download stalled.");
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models.Config;

namespace VkToDiscordReplication.Service;

internal sealed record VkMedia(string Label, string Url, string? Thumbnail, IEnumerable<string> Downloads,
    long Duration = 0, long Size = 0, bool IsGif = false, bool CanExtract = false, bool IsPhoto = false,
    bool IsWebm = false);

internal sealed class MediaService(string directory, AppConfigDataItem config)
{
    internal const long RequestFileBudget = 24 * 1024 * 1024;
    internal const int MaxFiles = 10;
    private const long PreviewLimit = 3 * 1024 * 1024;
    private static readonly string Assets = Path.Combine(AppContext.BaseDirectory, "Assets");
    private readonly int _durationLimit = Math.Clamp(config.MaxVideoDurationSeconds, 1, 3600);

    internal long FileLimit => Math.Clamp(config.DiscordUploadLimitMiB, 1, 24) * 1024L * 1024L;

    internal async Task<(string? File, string? Thumbnail)> DownloadAsync(VkMedia media, long availableBytes, CancellationToken token)
    {
        long limit = Math.Min(FileLimit, availableBytes);
        bool canDownload = limit > 0 && media.Duration <= _durationLimit && media.Size <= limit;

        string extension = media.IsPhoto ? ".img" : media.IsGif ? ".gif" : media.IsWebm ? ".webm" : ".mp4";
        string path = NextPath(extension);
        foreach (string url in canDownload ? media.Downloads.Take(3) : [])
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            if (await HttpService.DownloadVkMediaAsync(url, path, limit, timeout.Token)
                && (media.IsPhoto ? PhotoExtension(path) != null : await IsPlayableAsync(path, extension, media.Duration, token)))
                return (path, media.Thumbnail);
        }

        string? thumbnail = media.Thumbnail;
        if (media.CanExtract && !token.IsCancellationRequested && (canDownload || thumbnail == null))
        {
            string byteLimit = limit.ToString(CultureInfo.InvariantCulture);
            string fittingMp4 = $"b[ext=mp4][filesize<=?{byteLimit}][filesize_approx<=?{byteLimit}]";
            var args = new List<string>
            {
                "--ignore-config", "--no-cache-dir", "--no-playlist", "--use-extractors", "vk",
                "--socket-timeout", "8", "--retries", "0", "--fragment-retries", "0",
                "-f", fittingMp4 + "[height<=720]/" + fittingMp4 + "/b[ext=mp4]"
            };
            if (!string.IsNullOrWhiteSpace(config.YtDlpProxy))
                args.AddRange(["--proxy", config.YtDlpProxy]);

            var tool = OperatingSystem.IsWindows() ? "yt_dlp_win.exe" : "yt_dlp_linux";
            string adjacent = Path.Combine(AppContext.BaseDirectory, tool);
            string executable = File.Exists(adjacent) ? adjacent : "yt-dlp";
            using var metadata = new MemoryStream();
            if (await RunToolAsync(executable, [.. args, "--dump-single-json", "--skip-download", "--", media.Url],
                metadata, 4 * 1024 * 1024, TimeSpan.FromSeconds(14), token) == true)
            {
                try
                {
                    using var json = JsonDocument.Parse(metadata.ToArray());
                    var item = json.RootElement;
                    thumbnail ??= UrlHelper.WebUrl(item.String("thumbnail"));
                    double? duration = ReadDuration(item.Get("duration"));
                    long size = Math.Max(item.Number("filesize"), item.Number("filesize_approx"));
                    if (canDownload && duration is > 0 && duration <= _durationLimit && size <= limit && !item.Flag("is_live"))
                    {
                        await using (var output = File.Create(path))
                        {
                            bool? complete = await RunToolAsync(executable,
                                [.. args, "--no-progress", "--max-filesize", byteLimit,
                                    "-o", "-", "--", media.Url],
                                output, limit, TimeSpan.FromSeconds(35), token);
                            if (complete != true)
                                return (null, thumbnail);
                        }
                        if (await IsPlayableAsync(path, ".mp4", duration.Value, token))
                            return (path, thumbnail);
                    }
                }
                catch (JsonException)
                {
                    // Extractors can return incomplete metadata when the source changes.
                }
            }
        }
        return (null, thumbnail);
    }

    internal async Task<string?> PreviewAsync(VkMedia media, string? thumbnail, string? downloaded)
    {
        string output = NextPath(".jpg");
        string image = NextPath(".img");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        if (thumbnail != null && await HttpService.DownloadVkMediaAsync(thumbnail, image, PreviewLimit, timeout.Token)
            && await DrawPlayAsync(image, output, timeout.Token))
            return output;

        if (downloaded != null && await DrawPlayAsync(downloaded, output, CancellationToken.None))
            return output;

        return Placeholder(media);
    }

    internal static string? PhotoExtension(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        if (file.Length < header.Length)
            return null;
        file.ReadExactly(header);
        if (header[..3].SequenceEqual(new byte[] { 0xff, 0xd8, 0xff }))
            return ".jpg";
        if (header[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }))
            return ".png";
        if (header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8))
            return ".webp";
        return null;
    }

    private static string? Placeholder(VkMedia media)
    {
        string path = Path.Combine(Assets, media.IsGif ? "gif.png" : "video.png");
        return File.Exists(path) ? path : null;
    }

    private static async Task<bool> DrawPlayAsync(string source, string destination, CancellationToken token)
    {
        string play = Path.Combine(Assets, "play.png");
        if (!File.Exists(play))
            return false;

        bool? ok = await RunToolAsync("ffmpeg",
            ["-nostdin", "-loglevel", "error", "-y", "-filter_complex_threads", "1",
                "-protocol_whitelist", "file", "-format_whitelist", "mov,mp4,m4a,3gp,3g2,mj2,gif,matroska,webm,image2,jpeg_pipe,png_pipe,webp_pipe",
                "-i", source, "-i", play, "-filter_complex",
                "[0:v]scale=640:720:force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1[base];[base][1:v]overlay=(W-w)/2:(H-h)/2",
                "-frames:v", "1", "-threads", "1", "-q:v", "4", destination],
            Stream.Null, 4096, TimeSpan.FromSeconds(8), token);
        return ok == true && File.Exists(destination) && new FileInfo(destination).Length is > 0 and <= PreviewLimit;
    }

    private async Task<bool> IsPlayableAsync(string path, string extension, double knownDuration, CancellationToken token)
    {
        byte[] header = new byte[12];
        using (var input = File.OpenRead(path))
        {
            if (input.Length < 32)
                return false;
            input.ReadExactly(header);
        }
        bool signatureValid = extension switch
        {
            ".gif" => header.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || header.AsSpan(0, 6).SequenceEqual("GIF89a"u8),
            ".webm" => header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }),
            _ => header.AsSpan(4, 4).SequenceEqual("ftyp"u8)
        };
        if (!signatureValid)
            return false;

        using var probe = new MemoryStream();
        bool? inspected = await RunToolAsync("ffprobe",
            ["-v", "error", "-protocol_whitelist", "file", "-select_streams", "v:0",
                "-show_entries", "stream=codec_name:format=duration", "-of", "json", path],
            probe, 64 * 1024, TimeSpan.FromSeconds(6), token);
        if (inspected == null)
            return extension == ".gif" || knownDuration > 0 && knownDuration <= _durationLimit;
        if (inspected == false)
            return false;

        try
        {
            using var json = JsonDocument.Parse(probe.ToArray());
            string? codec = json.RootElement.Get("streams").Items().FirstOrDefault().String("codec_name");
            double duration = ReadDuration(json.RootElement.Get("format").Get("duration")) ?? knownDuration;
            return extension switch
            {
                ".gif" => codec == "gif" && duration <= _durationLimit,
                ".webm" => (codec is "vp8" or "vp9" or "av1") && duration > 0 && duration <= _durationLimit,
                _ => (codec is "h264" or "hevc" or "av1") && duration > 0 && duration <= _durationLimit
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static double? ReadDuration(JsonElement value)
    {
        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration)
            && double.IsFinite(duration) && duration > 0 ? duration : null;
    }

    private string NextPath(string extension) => Path.Combine(directory, $"{Guid.NewGuid():N}{extension}");

    // Null means the optional tool could not be started.
    private static async Task<bool?> RunToolAsync(string executable, IEnumerable<string> arguments,
        Stream output, long limit, TimeSpan limitTime, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limitTime);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        if (token.IsCancellationRequested)
            return false;
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return null;
        }

        Task stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        try
        {
            if (!await HttpService.CopyLimitedAsync(process.StandardOutput.BaseStream, output, limit, timeout.Token))
                return false;
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return false;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
            try { await stderr; }
            catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
        }
    }
}

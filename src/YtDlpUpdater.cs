using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace DownloadSearchAudio
{
    internal static class YtDlpUpdater
    {
        public const string Channel = "nightly";
        private const string LatestUrl = "https://api.github.com/repos/yt-dlp/yt-dlp-nightly-builds/releases/latest";
        private static readonly HttpClient Http = CreateClient();
        private static string _lastETag;
        private static string _lastVersion;

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            string version = typeof(YtDlpUpdater).Assembly.GetName().Version.ToString(3);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("DownloadSearchAudio/" + version);
            return client;
        }

        // Adapted from YouTubeDownloader-Net10's UpdateChecker and its ETag cache.
        public static async Task<string> GetLatestVersionAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestUrl);
            if (_lastETag != null)
                request.Headers.TryAddWithoutValidation("If-None-Match", _lastETag);

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && _lastVersion != null)
                return _lastVersion;
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new HttpRequestException("GitHub denied the release check or its rate limit was reached.");
            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("GitHub did not return a nightly release version.");

            string version = tag.GetString();
            ParseVersion(version);
            _lastVersion = version;
            _lastETag = response.Headers.ETag?.ToString();
            return _lastVersion;
        }

        internal static Version ParseVersion(string value)
        {
            if (value != null && Regex.IsMatch(value, @"\A[0-9]{4}\.[0-9]{2}\.[0-9]{2}(?:\.[0-9]+)?\z")
                && Version.TryParse(value, out Version version))
                return version;
            throw new InvalidDataException("Could not read the yt-dlp version.");
        }

        public static async Task<string> ReadVersionAsync(string executable)
        {
            if (!File.Exists(executable))
                throw new FileNotFoundException("yt.exe was not found next to the application.");
            YtRunResult result = await RunAsync(executable, ["--ignore-config", "--version"], TimeSpan.FromSeconds(15))
                .ConfigureAwait(false);
            string version = result.Output.Trim();
            ParseVersion(version);
            return version;
        }

        // Run the official self-updater (as in YouTubeDownloader-Net10) on a
        // copy on the same volume, then swap only after the new binary runs.
        public static async Task InstallAsync(string target, IProgress<string> progress)
        {
            string staging = Path.Combine(AppPaths.BaseDir, ".yt-update-" + Guid.NewGuid().ToString("N"));
            string candidate = Path.Combine(staging, "yt.exe");
            string backup = Path.Combine(staging, "previous-yt.exe");
            bool keepBackup = false;
            Directory.CreateDirectory(staging);
            try
            {
                File.Copy(AppPaths.YtExe, candidate);
                progress.Report("Downloading yt-dlp " + target + " (" + Channel + ")...");
                await RunAsync(candidate, ["--ignore-config", "--update-to", Channel + "@" + target],
                    TimeSpan.FromMinutes(2)).ConfigureAwait(false);

                progress.Report("Verifying the downloaded yt-dlp...");
                if (await ReadVersionAsync(candidate).ConfigureAwait(false) != target)
                    throw new InvalidDataException("The downloaded yt-dlp did not report the expected version.");

                try
                {
                    File.Replace(candidate, AppPaths.YtExe, backup);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (File.Exists(backup))
                    {
                        keepBackup = true;
                        try { File.Move(backup, AppPaths.YtExe, overwrite: true); }
                        catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                        {
                            throw new IOException("Could not restore yt.exe. The previous copy is at " + backup, restoreError);
                        }
                        keepBackup = false;
                    }
                    throw;
                }
            }
            finally
            {
                if (!keepBackup)
                {
                    try { Directory.Delete(staging, recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static async Task<YtRunResult> RunAsync(string executable, string[] args, TimeSpan timeout)
        {
            Process process = null;
            Task<YtRunResult> run = YtDlpRunner.RunExecutableAsync(executable, args, null, p => process = p);
            YtRunResult result;
            try { result = await run.WaitAsync(timeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                YtDlpRunner.KillTree(process);
                await run.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                throw new TimeoutException("yt-dlp did not respond in time.");
            }
            if (result.ExitCode != 0)
            {
                string detail = DiagnosticSanitizer.Sanitize(result.Output.Trim());
                throw new IOException(string.IsNullOrEmpty(detail) ? "yt-dlp exited with an error." : detail);
            }
            return result;
        }
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace DownloadSearchAudio
{
    internal readonly record struct AudioPeak(short Min, short Max)
    {
        public AudioPeak Include(AudioPeak other) => new(Math.Min(Min, other.Min), Math.Max(Max, other.Max));
    }

    internal sealed class AudioWaveform
    {
        private readonly List<AudioPeak[]> _levels = new();
        private readonly double _bucketSeconds;

        public AudioWaveform(AudioPeak[] peaks, double bucketSeconds, double duration, int sampleRate)
        {
            _bucketSeconds = bucketSeconds;
            Duration = duration;
            SampleRate = sampleRate;
            _levels.Add(peaks);
            while (peaks.Length > 1)
            {
                var combined = new AudioPeak[(peaks.Length + 1) / 2];
                for (int i = 0; i < peaks.Length / 2; i++)
                    combined[i] = peaks[2 * i].Include(peaks[2 * i + 1]);
                if (peaks.Length % 2 != 0) combined[^1] = peaks[^1];
                _levels.Add(combined);
                peaks = combined;
            }
        }

        public double Duration { get; }
        public int SampleRate { get; }

        public AudioPeak PeakBetween(double start, double end)
        {
            int count = _levels[0].Length;
            int first = Math.Clamp((int)(start / _bucketSeconds), 0, count - 1);
            int last = Math.Clamp((int)Math.Ceiling(end / _bucketSeconds), first + 1, count);
            var peak = new AudioPeak();
            while (first < last)
            {
                // Take the largest aligned block contained in the pixel's time interval.
                int level = Math.Min(BitOperations.Log2((uint)(last - first)), BitOperations.TrailingZeroCount((uint)first));
                peak = peak.Include(_levels[level][first >> level]);
                first += 1 << level;
            }
            return peak;
        }
    }

    internal static class AudioTrimMedia
    {
        private const int WaveformRate = 8000;
        private const int PeakLimit = 720_000;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private readonly record struct AudioInfo(int SampleRate, double StreamDuration, double FileDuration);

        public static async Task<AudioWaveform> LoadWaveformAsync(string path, CancellationToken token)
        {
            AudioInfo info = await ProbeAsync(path, token).ConfigureAwait(false);
            var peaks = new List<AudioPeak>();
            int bucketFrames = Math.Clamp((int)Math.Ceiling(Math.Max(info.StreamDuration, info.FileDuration)
                * WaveformRate / PeakLimit), 16, 8000);
            int framesInPeak = 0;
            long frameCount = 0;
            var current = new AudioPeak();
            using var ffmpeg = Start(AppPaths.FfmpegExe, FfmpegArgs(path,
                "-ac", "2", "-ar", WaveformRate.ToString(Invariant), "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1"));
            using var cancellation = token.Register(() => Kill(ffmpeg));
            Task<string> errors = ffmpeg.StandardError.ReadToEndAsync();
            byte[] bytes = new byte[64 * 1024];
            Stream pcm = ffmpeg.StandardOutput.BaseStream;
            try
            {
                int carry = 0;
                int read;
                while ((read = await pcm.ReadAsync(bytes.AsMemory(carry), token).ConfigureAwait(false)) > 0)
                {
                    int available = read + carry;
                    int offset = 0;
                    for (; offset + 4 <= available; offset += 4)
                    {
                        short left = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset, 2));
                        short right = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset + 2, 2));
                        current = current.Include(new AudioPeak(Math.Min(left, right), Math.Max(left, right)));
                        frameCount++;
                        if (++framesInPeak != bucketFrames) continue;

                        peaks.Add(current);
                        framesInPeak = 0;
                        current = default;
                        if (peaks.Count != PeakLimit) continue;

                        // Keep the cap even when duration metadata is missing or inaccurate.
                        for (int i = 0; i < PeakLimit / 2; i++)
                            peaks[i] = peaks[2 * i].Include(peaks[2 * i + 1]);
                        peaks.RemoveRange(PeakLimit / 2, PeakLimit / 2);
                        bucketFrames *= 2;
                    }
                    carry = available - offset;
                    Buffer.BlockCopy(bytes, offset, bytes, 0, carry);
                }
                await CheckExitAsync(ffmpeg, errors, token).ConfigureAwait(false);
                if (framesInPeak != 0) peaks.Add(current);
                if (peaks.Count == 0) throw new InvalidDataException("The file contains no decodable audio.");
                return new AudioWaveform(peaks.ToArray(), bucketFrames / (double)WaveformRate,
                    frameCount / (double)WaveformRate, info.SampleRate);
            }
            finally
            {
                Kill(ffmpeg);
                await ffmpeg.WaitForExitAsync().ConfigureAwait(false);
            }
        }

        public static async Task SaveAsync(string source, string destination, AudioWaveform wave,
            double start, double end, bool mp3, CancellationToken token)
        {
            if (!File.Exists(source)) throw new FileNotFoundException("The source audio file could not be found.");
            if (start < 0 || !(end > start) || end > wave.Duration)
                throw new ArgumentException("Enter a valid start and end time.");
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a new file name to keep the source audio file.");
            if (File.Exists(destination)) throw new IOException("A file with this name already exists. Choose a new name.");

            long first = (long)Math.Round(start * wave.SampleRate);
            long last = (long)Math.Round(end * wave.SampleRate);
            if (last <= first) throw new ArgumentException("The selected interval is shorter than one audio sample.");
            string staging = Path.Combine(Path.GetDirectoryName(destination),
                ".audio-fragment-" + Guid.NewGuid().ToString("N") + (mp3 ? ".mp3" : ".wav"));
            string filter = FormattableString.Invariant($"atrim=start_sample={first}:end_sample={last},asetpts=N/SR/TB");
            string[] encoding = mp3 ? ["-ac", "2", "-c:a", "libmp3lame", "-q:a", "0"] : ["-c:a", "pcm_s16le"];
            try
            {
                await CaptureAsync(AppPaths.FfmpegExe, FfmpegArgs(source, ["-af", filter,
                    .. encoding, "-map_metadata", "-1", "-f", mp3 ? "mp3" : "wav", "-n", staging]), token)
                    .ConfigureAwait(false);
                AudioInfo output = await ProbeAsync(staging, token).ConfigureAwait(false);
                double actual = output.StreamDuration > 0 ? output.StreamDuration : output.FileDuration;
                // MP3 container duration includes complete frames and encoder delay/padding.
                double tolerance = mp3 ? 3456.0 / output.SampleRate + 0.002 : 0.001;
                if (actual <= 0 || Math.Abs(actual - (last - first) / (double)wave.SampleRate) > tolerance)
                    throw new InvalidDataException("The saved audio did not match the selected duration.");
                token.ThrowIfCancellationRequested();
                File.Move(staging, destination);
            }
            finally
            {
                try { File.Delete(staging); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static async Task<AudioInfo> ProbeAsync(string path, CancellationToken token)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("The audio file could not be found.");
            string json = await CaptureAsync(AppPaths.FfprobeExe,
                ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=sample_rate,duration:format=duration",
                    "-of", "json", path], token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0
                || !streams[0].TryGetProperty("sample_rate", out var rate)
                || !int.TryParse(rate.GetString(), Invariant, out int sampleRate) || sampleRate <= 0)
                throw new InvalidDataException("The file does not contain a supported audio stream.");

            doc.RootElement.TryGetProperty("format", out var format);
            return new AudioInfo(sampleRate, DurationOf(streams[0]), DurationOf(format));
        }

        private static double DurationOf(JsonElement element) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty("duration", out var duration)
                && double.TryParse(duration.GetString(), NumberStyles.Float, Invariant, out double seconds)
                && double.IsFinite(seconds) && seconds > 0 ? seconds : 0;

        private static string[] FfmpegArgs(string path, params string[] output) =>
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-i", path, "-map", "0:a:0",
                "-vn", "-sn", "-dn", .. output];

        private static async Task<string> CaptureAsync(string exe, string[] args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var process = Start(exe, args);
            using var cancellation = token.Register(() => Kill(process));
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> errors = process.StandardError.ReadToEndAsync();
            await CheckExitAsync(process, errors, token).ConfigureAwait(false);
            return await output.ConfigureAwait(false);
        }

        private static async Task CheckExitAsync(Process process, Task<string> errors, CancellationToken token)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            string detail = await errors.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException(ErrorText(detail));
        }

        private static string ErrorText(string detail) =>
            string.IsNullOrWhiteSpace(detail) ? "The audio tool exited with an error." : detail.Trim();

        private static Process Start(string executable, string[] arguments)
        {
            if (!File.Exists(executable))
                throw new FileNotFoundException(Path.GetFileName(executable) + " is missing next to the application.");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            return Process.Start(start) ?? throw new IOException("Could not start " + Path.GetFileName(executable) + ".");
        }

        private static void Kill(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        internal sealed class SelectionStream : IWaveProvider, IDisposable
        {
            private readonly Process _process;
            private readonly Task<string> _errors;
            private readonly Stream _pcm;
            private int _stopping;

            public SelectionStream(string path, double start, double end)
            {
                _process = Start(AppPaths.FfmpegExe, ["-nostdin", "-hide_banner", "-loglevel", "error", "-xerror",
                    "-ss", start.ToString("0.000000", Invariant), "-i", path, "-map", "0:a:0",
                    "-t", (end - start).ToString("0.000000", Invariant), "-vn", "-sn", "-dn", "-ac", "2",
                    "-ar", "44100", "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1"]);
                _pcm = _process.StandardOutput.BaseStream;
                _errors = _process.StandardError.ReadToEndAsync();
            }

            public WaveFormat WaveFormat { get; } = new WaveFormat(44100, 16, 2);

            public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public int Read(Span<byte> buffer)
            {
                int total = 0;
                while (total < buffer.Length && Volatile.Read(ref _stopping) == 0)
                {
                    int read = _pcm.Read(buffer[total..]);
                    if (read == 0)
                    {
                        _process.WaitForExit();
                        if (Volatile.Read(ref _stopping) == 0 && _process.ExitCode != 0)
                            throw new IOException(ErrorText(_errors.GetAwaiter().GetResult()));
                        break;
                    }
                    total += read;
                }
                return total - total % WaveFormat.BlockAlign;
            }

            public void Interrupt()
            {
                if (Interlocked.Exchange(ref _stopping, 1) == 0) Kill(_process);
            }

            public void Dispose()
            {
                Interrupt();
                _process.WaitForExit();
                _process.Dispose();
            }
        }
    }
}

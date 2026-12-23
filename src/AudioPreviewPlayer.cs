using System;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace DownloadSearchAudio
{
    internal sealed class AudioPreviewPlayer : IDisposable
    {
        private sealed class Session
        {
            public string Path;
            public bool Selection;
            public IWaveProvider Reader;
            public IWavePlayer Output;
            public Action Interrupt;
            public Func<long> Position;
            public readonly TaskCompletionSource<bool> Stopped =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public int Cleaned;
        }

        private readonly object _sync = new object();
        private readonly SemaphoreSlim _transition = new SemaphoreSlim(1, 1);
        private Session _session;
        private int _requestId;
        private bool _requestedSelection;
        private bool _disposed;

        public event Action<string, Exception> PlaybackFailed;
        public event Action<string, bool> PlaybackChanged;
        public event Action<bool> SelectionChanged;
        public event Action<Exception> SelectionFailed;

        public Task PlayAsync(string path) => PlayCoreAsync(path, () => new AudioFileReader(path), null);

        public Task PlaySelectionAsync(string path, Func<IWaveProvider> open, Action<IWaveProvider> interrupt) =>
            PlayCoreAsync(path, open, interrupt);

        public double? SelectionPosition
        {
            get
            {
                lock (_sync)
                {
                    if (_session?.Position == null) return null;
                    try { return (double)_session.Position() / _session.Reader.WaveFormat.AverageBytesPerSecond; }
                    catch (InvalidOperationException) { return null; }
                }
            }
        }

        private async Task PlayCoreAsync(string path, Func<IWaveProvider> open, Action<IWaveProvider> interrupt)
        {
            bool selection = interrupt != null;
            int requestId;
            lock (_sync)
            {
                _requestedSelection = selection;
                requestId = ++_requestId;
            }
            await _transition.WaitAsync();
            try
            {
                if (!IsCurrent(requestId)) return;

                Session previous;
                lock (_sync) previous = _session;
                if (!selection && previous != null && !previous.Selection
                    && string.Equals(previous.Path, path, StringComparison.OrdinalIgnoreCase)
                    && previous.Output.PlaybackState == PlaybackState.Playing)
                    return;

                if (previous != null)
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_session, previous)) _session = null;
                    }
                    await StopSessionAsync(previous);
                }
                if (!IsCurrent(requestId)) return;

                IWaveProvider reader = await Task.Run(open);
                if (!IsCurrent(requestId))
                {
                    (reader as IDisposable)?.Dispose();
                    return;
                }

                IWavePlayer output = null;
                Session session = null;

                try
                {
                    var waveOut = new WaveOut();
                    output = waveOut;
                    session = new Session { Path = path, Selection = selection, Reader = reader, Output = output,
                        Interrupt = selection ? () => interrupt(reader) : null,
                        Position = selection ? waveOut.GetPosition : null };
                    output.PlaybackStopped += delegate(object sender, StoppedEventArgs args)
                    {
                        OnPlaybackStopped(session, args);
                    };
                    output.Init(reader);
                    lock (_sync)
                    {
                        if (_disposed || requestId != _requestId)
                        {
                            Cleanup(session);
                            return;
                        }
                        _session = session;
                    }
                    output.Play();
                    NotifyPlayback(session, true);
                }
                catch
                {
                    if (session != null)
                    {
                        lock (_sync)
                        {
                            if (ReferenceEquals(_session, session)) _session = null;
                        }
                        Cleanup(session);
                    }
                    else
                    {
                        if (output != null) try { output.Dispose(); } catch { }
                        (reader as IDisposable)?.Dispose();
                    }
                    throw;
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(requestId)) NotifyFailure(path, selection, ex);
            }
            finally
            {
                _transition.Release();
            }
        }

        public Task StopAsync() => StopAsync(false);
        public Task StopSelectionAsync() => StopAsync(true);

        private async Task StopAsync(bool selection)
        {
            int requestId;
            lock (_sync)
            {
                if (_requestedSelection != selection) return;
                requestId = ++_requestId;
            }
            await _transition.WaitAsync();
            try
            {
                if (!IsCurrent(requestId)) return;
                Session current;
                lock (_sync)
                {
                    current = _session;
                    if (current?.Selection != selection) return;
                    _session = null;
                }
                if (current != null) await StopSessionAsync(current);
            }
            finally
            {
                _transition.Release();
            }
        }

        private bool IsCurrent(int requestId)
        {
            lock (_sync) return !_disposed && requestId == _requestId;
        }

        private void OnPlaybackStopped(Session session, StoppedEventArgs args)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_session, session)) _session = null;
            }
            Cleanup(session);
            NotifyPlayback(session, false);
            if (args.Exception != null)
            {
                bool report;
                lock (_sync) report = !_disposed;
                if (report) NotifyFailure(session.Path, session.Selection, args.Exception);
            }
        }

        private void NotifyPlayback(Session session, bool playing)
        {
            if (session.Selection) SelectionChanged?.Invoke(playing);
            else PlaybackChanged?.Invoke(session.Path, playing);
        }

        private void NotifyFailure(string path, bool selection, Exception error)
        {
            if (selection) SelectionFailed?.Invoke(error);
            else PlaybackFailed?.Invoke(path, error);
        }

        private static async Task StopSessionAsync(Session session)
        {
            session.Interrupt?.Invoke();
            try { session.Output.Stop(); }
            catch { Cleanup(session); }

            Task completed = await Task.WhenAny(session.Stopped.Task, Task.Delay(2000));
            if (!ReferenceEquals(completed, session.Stopped.Task)) Cleanup(session);
        }

        private static void Cleanup(Session session)
        {
            if (Interlocked.Exchange(ref session.Cleaned, 1) != 0) return;
            try { session.Output.Dispose(); } catch { }
            try { (session.Reader as IDisposable)?.Dispose(); } catch { }
            session.Stopped.TrySetResult(true);
        }

        public void Dispose()
        {
            Session current;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                ++_requestId;
                current = _session;
                _session = null;
            }

            if (current != null)
                _ = StopSessionAsync(current);
        }
    }
}

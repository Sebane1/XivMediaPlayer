using LibVLCSharp.Shared;
using MediaPlayerCore.YtDlp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.CoreAudioApi;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MediaPlayerCore {
  public class MediaObject : IDisposable {
    private IMediaGameObject _playerObject;
    private IMediaGameObject _camera;
    private SoundType _soundType;
    private bool _spatialAllowed;
    private LibVLC libVLC;
    private MediaPlayer _vlcPlayer;
    private MediaManager _parent;

    private MemoryMappedFile _vlcMappedFile;
    private MemoryMappedViewAccessor _vlcMappedViewAccessor;
    private byte[] _audioCopyBuffer = Array.Empty<byte>();
    private IntPtr _vlcBuffer = IntPtr.Zero;

    private IWavePlayer _waveOut;
    private WaveFormat _waveFormat;
    private BufferedWaveProvider _bufferedWaveProvider;
    private PanningSampleProvider _panningProvider;
    private VolumeSampleProvider _volumeProvider;
    private bool _isPlayingAudio = false;
    private bool _isLiveStream;

    public float Pan {
      get => _panningProvider?.Pan ?? 0;
      set {
        if (_panningProvider != null) {
          _panningProvider.Pan = Math.Clamp(value, -1f, 1f);
        }
      }
    }

    public event EventHandler<MediaError> OnErrorReceived;
    public event EventHandler<string> PlaybackStopped;
    public event EventHandler<string> PlaybackFinished;

    private string _soundPath;
    private string _libVLCPath;

    private uint _width = 1280;
    private uint _height = 720;

    /// <summary>
    /// RGBA is used, so 4 byte per pixel, or 32 bits.
    /// </summary>
    private const uint _bytePerPixel = 4;

    /// <summary>
    /// the number of bytes per "line"
    /// For performance reasons inside the core of VLC, it must be aligned to multiples of 32.
    /// </summary>
    private uint _pitch;

    /// <summary>
    /// The number of lines in the buffer.
    /// For performance reasons inside the core of VLC, it must be aligned to multiples of 32.
    /// </summary>
    private uint _lines;
    private float volumePercentage = 1;
    private float _baseVolume = 1;
    private bool _vlcWasAbleToStart;
    /// <summary>Innermost VLC error-level log message of the current open attempt.</summary>
    private volatile string? _lastVlcErrorMessage;
    /// <summary>Set once VLC reports Playing for the current open attempt.</summary>
    private volatile bool _playbackReachedPlaying;
    /// <summary>Guards the single proxy-open retry per play attempt.</summary>
    private bool _proxyOpenRetried;
    private bool _disposed;
    private bool _isDisposing;
    private readonly object _disposeLock = new object();

    // Frame generation stamp only the stream holding the current MediaManager generation may write LastFrame
    public int Generation { get; set; }

    private bool _audioOnly;
    private long _pendingResumeSeekMs;
    private int _audioVisualSampleBytes;

    public bool IsPendingResumeSeek => _pendingResumeSeekMs > 0;

    public MediaObject(MediaManager parent, IMediaGameObject playerObject, IMediaGameObject camera,
      SoundType soundType, string soundPath, string libVLCPath, bool spatialAllowed, bool audioOnly = false) {
      _playerObject = playerObject;
      _audioOnly = audioOnly;
      _soundPath = soundPath;
      _camera = camera;
      _libVLCPath = libVLCPath;
      _parent = parent;
      this._soundType = soundType;
      _spatialAllowed = spatialAllowed;
      _pitch = Align(_width * _bytePerPixel);
      _lines = Align(_height);
      _vlcMappedFile = MemoryMappedFile.CreateNew(null, _pitch * _lines);
      _vlcMappedViewAccessor = _vlcMappedFile.CreateViewAccessor();
      _vlcBuffer = _vlcMappedViewAccessor.SafeMemoryMappedViewHandle.DangerousGetHandle();
      _parent.OnCleanupTime += _parent_OnCleanupTime;
    }

    private void _parent_OnCleanupTime(object? sender, EventArgs e) {
      Invalidated = true;
    }

    private static uint Align(uint size) {
      if (size % 32 == 0) {
        return size;
      }
      return ((size / 32) + 1) * 32;
    }

    public IMediaGameObject CharacterObject { get => _playerObject; set => _playerObject = value; }
    public float Volume {
      get {
        try {
          if (_vlcPlayer != null) {
            return _vlcPlayer.Volume;
          }
        } catch { }
        return 0;
      }
      set {
        if (_vlcPlayer != null) {
          try {
            float clampedValue = Math.Max(0f, value);
            float scale = clampedValue;
            if (clampedValue <= 1.0f) {
                // Apply a cubic curve below 100% to simulate logarithmic human hearing perception
                scale = (float)Math.Pow(clampedValue, 3);
            } else {
                // Keep linear scaling above 100% (volume boost) to prevent exponential speaker blowouts
                scale = 1.0f + (clampedValue - 1.0f);
            }

            int newValue = (int)(scale * 100f);
            if (newValue != _vlcPlayer.Volume) {
              _baseVolume = newValue;
              _vlcPlayer.Volume = (int)((float)newValue * volumePercentage);
              if (_volumeProvider != null) {
                  _volumeProvider.Volume = ((float)newValue / 100f * volumePercentage) * 2.0f; // Boost spatial audio to match native VLC output
              }
            }
          } catch (Exception e) { OnErrorReceived?.Invoke(this, new MediaError() { Exception = e }); }
        }
      }
    }
    public PlaybackState PlaybackState {
      get {
        if (_vlcPlayer != null) {
          try {
            var state = _vlcPlayer.State;
            if (state == LibVLCSharp.Shared.VLCState.Playing
                || state == LibVLCSharp.Shared.VLCState.Buffering
                || state == LibVLCSharp.Shared.VLCState.Opening) {
              return PlaybackState.Playing;
            }
            if (state == LibVLCSharp.Shared.VLCState.Paused) return PlaybackState.Paused;
            return PlaybackState.Stopped;
          } catch {
            return PlaybackState.Stopped;
          }
        } else {
          return PlaybackState.Stopped;
        }
      }
    }
    
    public LibVLCSharp.Shared.VLCState VlcState => _vlcPlayer?.State ?? LibVLCSharp.Shared.VLCState.Stopped;

    /// <summary>Whether VLC supports timecode seeks for the current source.</summary>
    public bool IsTimecodeSeekable {
      get {
        if (_vlcPlayer == null || _isLiveStream) return false;
        try { return _vlcPlayer.IsSeekable; } catch { return false; }
      }
    }

    public bool IsLiveStream => _isLiveStream;

    private int PrepareSabrResumeSeek(string mediaPath, int startTimeMs)
    {
      if (startTimeMs > 0 && YtDlpManager.IsSabrLocalFile(mediaPath))
      {
        _pendingResumeSeekMs = startTimeMs;
        return 0;
      }

      _pendingResumeSeekMs = 0;
      return startTimeMs;
    }

    private void TryApplyPendingSabrResumeSeek()
    {
      if (_pendingResumeSeekMs <= 0 || _vlcPlayer == null || _disposed || _isLiveStream)
      {
        return;
      }

      long targetMs = _pendingResumeSeekMs;
      long availableMs = Length;
      const long safetyMs = 3000;

      bool stillDownloading = YtDlpManager.IsSabrLocalFile(_soundPath)
        && (_parent.IsSabrDownloadActive?.Invoke(_soundPath) ?? false);

      if (stillDownloading && availableMs > 0 && availableMs < targetMs - safetyMs)
      {
        return;
      }

      long seekMs = targetMs;
      if (_parent.SeekTimeClamper != null)
      {
        seekMs = _parent.SeekTimeClamper(seekMs);
      }
      else if (availableMs > safetyMs)
      {
        seekMs = Math.Min(seekMs, availableMs - safetyMs);
      }

      _pendingResumeSeekMs = 0;

      try
      {
        _vlcPlayer.Time = seekMs;
        _bufferedWaveProvider?.ClearBuffer();
        if (_vlcPlayer.State == LibVLCSharp.Shared.VLCState.Paused)
        {
          _vlcPlayer.SetPause(false);
        }
      }
      catch (Exception ex)
      {
        Debug.WriteLine($"[MediaObject] Pending SABR resume seek failed: {ex}");
      }
    }

    private static bool IsBenignVlcLogMessage(string message)
      => message.Contains("DEMUX_GET_TIME", StringComparison.OrdinalIgnoreCase)
        || message.Contains("DEMUX_GET_LENGTH", StringComparison.OrdinalIgnoreCase)
        || message.Contains("DEMUX_GET_PTS", StringComparison.OrdinalIgnoreCase)
        || message.Contains("ES_OUT_SET_(GROUP_)PCR", StringComparison.OrdinalIgnoreCase)
        // These are produced by VLC's FFmpeg bridge when a non-seekable HTTP
        // source has no reference clock. They are not decode failures.
        || message.Contains("Timestamp conversion failed", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Could not convert timestamp", StringComparison.OrdinalIgnoreCase)
        // VLC's prefetch module can emit this while input is deliberately
        // paused at a progressive cache frontier. It is not a decoder failure.
        || message.Contains("reading while paused (buggy demux?)", StringComparison.OrdinalIgnoreCase)
        || message.Contains("dav1d", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Decoder feed error", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Failed to set on top", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Aggregates the VLC failure context: the target URL and the innermost VLC
    /// log message captured from libVLC.Log, instead of only generic text.
    /// Kept on a single line because consumers only log the first line.
    /// </summary>
    private string BuildPlaybackErrorMessage() {
      var message = new System.Text.StringBuilder("VLC player encountered an error during playback.");
      string source = _soundPath ?? "";
      if (!string.IsNullOrEmpty(source)) {
        message.Append(" Source: ");
        message.Append(source.Length > 200 ? source.Substring(0, 200) + "..." : source);
      }
      string? vlcDetail = _lastVlcErrorMessage;
      if (!string.IsNullOrEmpty(vlcDetail)) {
        message.Append(" | VLC detail: ");
        message.Append(vlcDetail.Length > 300 ? vlcDetail.Substring(0, 300) + "..." : vlcDetail);
      }
      return message.ToString();
    }

    /// <summary>
    /// Re-validates the StreamProxy session behind the current proxy MRL and
    /// retries the VLC open once. Returns false when playback already started,
    /// the source is not proxied, the session was torn down, or the single
    /// retry was already used.
    /// </summary>
    private bool TryRetryProxyOpenOnce() {
      if (_proxyOpenRetried || _disposed || _isDisposing || _vlcPlayer == null) {
        return false;
      }
      _proxyOpenRetried = true;

      string? sessionId = TryGetProxySessionId(_soundPath);
      if (sessionId == null) {
        return false;
      }
      if (!StreamProxy.Instance.IsSessionRegistered(sessionId)) {
        Debug.WriteLine("[MediaObject] Proxy session was torn down before the open completed; not retrying.");
        return false;
      }

      try {
        Debug.WriteLine("[MediaObject] Proxy session re-validated; retrying VLC open once.");
        return _vlcPlayer.Play();
      } catch (Exception ex) {
        Debug.WriteLine($"[MediaObject] Proxy open retry failed: {ex.Message}");
        return false;
      }
    }

    /// <summary>
    /// Extracts the sid from a local StreamProxy MRL (http://127.0.0.1:port/...?sid=...).
    /// </summary>
    private static string? TryGetProxySessionId(string? mediaPath) {
      if (string.IsNullOrEmpty(mediaPath)) {
        return null;
      }
      if (!mediaPath.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase)
          && !mediaPath.Contains("localhost", StringComparison.OrdinalIgnoreCase)) {
        return null;
      }

      try {
        var uri = new Uri(mediaPath);
        foreach (string part in uri.Query.TrimStart('?').Split('&')) {
          string[] pair = part.Split('=', 2);
          if (pair.Length == 2 && pair[0] == "sid" && !string.IsNullOrEmpty(pair[1])) {
            return Uri.UnescapeDataString(pair[1]);
          }
        }
      } catch { }

      return null;
    }

    public long Time {
      get {
        if (_vlcPlayer == null || _isLiveStream) {
          return 0;
        }

        try {
          // Some HTTP VOD demuxers report non-seekable even though VLC still
          // provides a valid playback clock.  Progress display and room sync
          // need that clock; seekability is enforced by the setter instead.
          return _vlcPlayer.Time;
        } catch {
          return 0;
        }
      }
      set {
        // The clamp is for a growing YouTube SABR file.  Applying it to every
        // MediaObject makes unrelated sources inherit SABR's temporary buffer
        // frontier (and can turn a normal sync seek into a zero-time seek).
        if (YtDlpManager.IsSabrLocalFile(_soundPath) && _parent?.SeekTimeClamper != null)
        {
          value = _parent.SeekTimeClamper(value);
        }

        if (_vlcPlayer != null) {
          try {
            if (_isLiveStream || (!_vlcPlayer.IsSeekable && _vlcPlayer.State == LibVLCSharp.Shared.VLCState.Playing))
            {
              if (!_isLiveStream && YtDlpManager.IsSabrLocalFile(_soundPath))
              {
                ChangeVideoStream(_soundPath, _width, (int)value);
                return;
              }

              return; // Cannot seek live/non-seekable streams
            }
          } catch {}

          if (_vlcPlayer.State == LibVLCSharp.Shared.VLCState.Ended || _vlcPlayer.State == LibVLCSharp.Shared.VLCState.Stopped) {
            ChangeVideoStream(_soundPath, _width, (int)value);
          } else {
            _vlcPlayer.Time = value;
            _bufferedWaveProvider?.ClearBuffer();
          }
        }
      }
    }

    public long Length {
      get {
        if (_vlcPlayer == null || _isLiveStream) {
          return 0;
        }

        try {
          // Duration can be known for a non-seekable VOD, so do not hide it
          // from the progress UI merely because seeking is unavailable.
          long length = _vlcPlayer.Length;
          return length > 0 ? length : 0;
        } catch {
          return 0;
        }
      }
    }

    /// <summary>
    /// VLC's normalized playback position. Unlike Length, this is often
    /// available for HTTP VODs whose total duration is not exposed yet.
    /// </summary>
    public float Position {
      get {
        if (_vlcPlayer == null || _isLiveStream) {
          return 0f;
        }

        try {
          return Math.Clamp(_vlcPlayer.Position, 0f, 1f);
        } catch {
          return 0f;
        }
      }
    }

    public void Pause() {
      _vlcPlayer?.SetPause(true);
    }
    public void Resume() {
      _vlcPlayer?.SetPause(false);
    }

    /// <summary>
    /// Ensures VLC is playing when media is loaded. Safe to call repeatedly.
    /// </summary>
    public bool EnsurePlaying() {
      if (_disposed || _vlcPlayer == null) {
        return false;
      }

      try {
        var state = _vlcPlayer.State;
        if (state == LibVLCSharp.Shared.VLCState.Playing) {
          return true;
        }

        if (state == LibVLCSharp.Shared.VLCState.Paused) {
          _vlcPlayer.SetPause(false);
          state = _vlcPlayer.State;
          return state == LibVLCSharp.Shared.VLCState.Playing
            || state == LibVLCSharp.Shared.VLCState.Buffering
            || state == LibVLCSharp.Shared.VLCState.Opening;
        }

        if (state == LibVLCSharp.Shared.VLCState.Stopped
            || state == LibVLCSharp.Shared.VLCState.Ended
            || state == LibVLCSharp.Shared.VLCState.Error) {
          bool playResult = _vlcPlayer.Play();
          state = _vlcPlayer.State;
          return playResult && (state == LibVLCSharp.Shared.VLCState.Playing
            || state == LibVLCSharp.Shared.VLCState.Buffering
            || state == LibVLCSharp.Shared.VLCState.Opening);
        }

        return state == LibVLCSharp.Shared.VLCState.Opening
          || state == LibVLCSharp.Shared.VLCState.Buffering;
      } catch {
        return false;
      }
    }

    public SoundType SoundType { get => _soundType; set => _soundType = value; }
    public string SoundPath { get => _soundPath; set => _soundPath = value; }
    public IMediaGameObject Camera { get => _camera; set => _camera = value; }
    public bool Invalidated { get; internal set; }
    public bool SpatialAllowed { get => _spatialAllowed; set => _spatialAllowed = value; }
    public MediaManager Parent { get => _parent; set => _parent = value; }
    public bool IsDisposed => _disposed || _isDisposing;

    public void Stop() {
      PlaybackStopped?.Invoke(this, "OK");
      if (_waveOut != null) {
        try { _waveOut.Stop(); } catch { }
      }
      if (_vlcPlayer != null) {
        try {
          _vlcPlayer?.Stop();
        } catch (Exception e) { OnErrorReceived?.Invoke(this, new MediaError() { Exception = e }); }
      }
      Invalidated = true;
    }

    private static bool NeedsVideoCallbacks(string mediaPath, bool audioOnly)
    {
      return !audioOnly;
    }

    private static bool IsNetworkMediaPath(string mediaPath)
      => mediaPath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
        || mediaPath.StartsWith("rtmp", StringComparison.OrdinalIgnoreCase)
        || mediaPath.StartsWith("rtsp", StringComparison.OrdinalIgnoreCase)
        || mediaPath.StartsWith("srt:", StringComparison.OrdinalIgnoreCase);

    private bool TryResolvePlaybackPath(ref string mediaPath)
    {
      mediaPath = _parent.ResolvePlaybackPath(mediaPath);
      if (!YtDlpManager.IsSabrLocalFile(mediaPath) || File.Exists(mediaPath))
      {
        return true;
      }

      OnErrorReceived?.Invoke(this, new MediaError()
      {
        Exception = new FileNotFoundException($"SABR file not ready: {mediaPath}"),
      });
      return false;
    }

    private static bool IsHlsMediaPath(string mediaPath)
      => YtDlpManager.IsHlsStreamUrl(mediaPath)
        || mediaPath.Contains("/stream.m3u8", StringComparison.OrdinalIgnoreCase);

    private static void ApplyHttpHeadersToMedia(Media media, Dictionary<string, string>? httpHeaders, string defaultUserAgent)
    {
      string userAgent = defaultUserAgent;
      if (httpHeaders != null)
      {
        if (httpHeaders.TryGetValue("User-Agent", out string headerUserAgent) && !string.IsNullOrWhiteSpace(headerUserAgent))
        {
          userAgent = headerUserAgent;
        }

        if (httpHeaders.TryGetValue("Referer", out string referer) && !string.IsNullOrWhiteSpace(referer))
        {
          media.AddOption($":http-referrer={referer}");
        }

        if (httpHeaders.TryGetValue("Cookie", out string cookie) && !string.IsNullOrWhiteSpace(cookie))
        {
          media.AddOption($":http-cookie={cookie.Replace("#", "%23", StringComparison.Ordinal)}");
        }
      }

      media.AddOption($":http-user-agent={userAgent}");
    }

    public void Play(string mediaPath, float volume, int startTimeMs, Dictionary<string, string>? httpHeaders, string? slaveAudioPath = null, bool isLiveStream = false) {
      Task.Run(async delegate {
        try {
          if (!string.IsNullOrEmpty(mediaPath) && PlaybackState == PlaybackState.Stopped) {
            try {
              _soundPath = mediaPath;
              _isLiveStream = isLiveStream;
              _lastVlcErrorMessage = null;
              _playbackReachedPlaying = false;
              _proxyOpenRetried = false;
              if (_isLiveStream) {
                startTimeMs = 0;
                slaveAudioPath = null;
              } else {
                startTimeMs = PrepareSabrResumeSeek(mediaPath, startTimeMs);
              }
              if (!TryResolvePlaybackPath(ref mediaPath))
              {
                return;
              }
              _soundPath = mediaPath;
              lock (_parent.FrameLock) {
                _parent.LastFrame = Array.Empty<byte>();
                _parent.LastFrameWidth = 0;
                _parent.LastFrameHeight = 0;
                _parent.LastFrameTrueWidth = 0;
                _parent.LastFrameTrueHeight = 0;
                _parent.LastFrameCount++;
              }
              string location = _libVLCPath + @"\libvlc\win-x64";
              Debug.WriteLine($"[MediaObject] Initializing VLC from: {location}");
              Debug.WriteLine($"[MediaObject] Media path: {mediaPath.Substring(0, Math.Min(100, mediaPath.Length))}...");

              Core.Initialize(location);
              string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

              var vlcArgs = new List<string> {
                "--vout=none", 
                "--http-reconnect"
              };

              libVLC = new LibVLC(vlcArgs.ToArray());

              // Hook VLC's internal log to catch errors
              libVLC.Log += (s, e) => {
                if (IsBenignVlcLogMessage(e.Message)) {
                  return;
                }

                if (e.Level >= LogLevel.Error) {
                  Debug.WriteLine($"[VLC-{e.Level}] {e.Module}: {e.Message}");
                  _lastVlcErrorMessage = $"VLC [{e.Level}] {e.Module}: {e.Message}";
                  OnErrorReceived?.Invoke(this, new MediaError() { Exception = new Exception($"VLC [{e.Level}] {e.Module}: {e.Message}") });
                } else if (e.Level >= LogLevel.Warning) {
                  Debug.WriteLine($"[VLC-{e.Level}] {e.Module}: {e.Message}");
                }
              };

              var media = new Media(libVLC, mediaPath, IsNetworkMediaPath(mediaPath)
                ? FromType.FromLocation : FromType.FromPath);
              
              if (_audioOnly) {
                  media.AddOption(":no-video");
              }
              if (!string.IsNullOrEmpty(slaveAudioPath)) {
                  media.AddOption($":input-slave={slaveAudioPath}");
              }

              if (mediaPath.StartsWith("rtsp")) {
                  if (_audioOnly) {
                      media.AddOption(":network-caching=300");
                  } else {
                      media.AddOption(":network-caching=30");
                      media.AddOption(":clock-jitter=0");
                      media.AddOption(":drop-late-frames");
                      media.AddOption(":skip-frames");
                  }
              } else if (_isLiveStream) {
                  media.AddOption(":network-caching=3000");
                  media.AddOption(":live-caching=3000");
                  media.AddOption(":clock-jitter=0");
              } else if (YtDlpManager.IsSabrLocalFile(mediaPath)) {
                  media.AddOption(":file-caching=3000");
              } else if (YtDlpManager.IsSabrProxyUrl(mediaPath)) {
                  media.AddOption(":network-caching=5000");
              } else {
                  media.AddOption(":network-caching=2000");
              }
              
              if (!_isLiveStream && startTimeMs > 0) {
                  media.AddOption($":start-time={(startTimeMs / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture)}");
              }

              ApplyHttpHeadersToMedia(media, httpHeaders, userAgent);
              
              lock (_disposeLock) {
                if (_disposed || _isDisposing) {
                   media.Dispose();
                   return;
                }

                _vlcPlayer = new MediaPlayer(media);
                
                if (_spatialAllowed) {
                    _vlcPlayer.SetAudioFormat("s16l", 48000, 1);
                    _vlcPlayer.SetAudioCallbacks(PlayAudio, PauseAudio, ResumeAudio, FlushAudio, DrainAudio);
                    
                    _waveFormat = new WaveFormat(48000, 16, 1);
                    _bufferedWaveProvider = new BufferedWaveProvider(_waveFormat);
                    _bufferedWaveProvider.BufferDuration = TimeSpan.FromSeconds(10);
                    _bufferedWaveProvider.DiscardOnBufferOverflow = true;
                    
                    _panningProvider = new PanningSampleProvider(_bufferedWaveProvider.ToSampleProvider());
                    _panningProvider.Pan = 0;
                    
                    _volumeProvider = new VolumeSampleProvider(_panningProvider);
                    _volumeProvider.Volume = (_baseVolume / 100f) * 2.0f; // Scale 0-100 to 0-1, boosted for spatial compensation
                    
                    TryInitSpatialAudioOutput(_volumeProvider, latencyMs: 150);
                }

                _vlcPlayer.Stopped += delegate {
                  lock (_parent.FrameLock) {
                    _parent.LastFrame = Array.Empty<byte>();
                    _parent.LastFrameWidth = 0;
                _parent.LastFrameHeight = 0;
                _parent.LastFrameTrueWidth = 0;
                _parent.LastFrameTrueHeight = 0;
                    _parent.LastFrameCount++;
                  }
                };
                _vlcPlayer.EndReached += delegate {
                  PlaybackFinished?.Invoke(this, "OK");
                };
                _vlcPlayer.Playing += (s, e) => {
                  _playbackReachedPlaying = true;
                };
                _vlcPlayer.EncounteredError += (s, e) => {
                  Debug.WriteLine("[MediaObject] VLC EncounteredError event fired!");
                  if (!_playbackReachedPlaying && TryRetryProxyOpenOnce()) {
                    // The open failed before playback started; the proxy session
                    // re-validated and the retry was accepted. Let VLC recover.
                    return;
                  }
                  OnErrorReceived?.Invoke(this, new MediaError() { Exception = new Exception(BuildPlaybackErrorMessage()) });
                };
                if (NeedsVideoCallbacks(mediaPath, _audioOnly)) {
                    _vlcPlayer.SetVideoFormatCallbacks(VideoFormatSetup, null);
                    _vlcPlayer.SetVideoCallbacks(Lock, null, Display);
                }
              }

              _baseVolume = volume;
              Volume = volume;
              
              long exactSeekMs = _isLiveStream ? 0 : startTimeMs;
              if (!_isLiveStream) {
                _vlcPlayer.Playing += (s, e) => {
                    if (exactSeekMs > 0) {
                        // Fire exact seek to correct keyframe snapping margin of error
                        Task.Run(async () => {
                          await Task.Delay(2000); // Bypass plugin load lag spike
                              if (_vlcPlayer != null) {
                                  _vlcPlayer.Time = exactSeekMs;
                                  _bufferedWaveProvider?.ClearBuffer();
                              }
                          exactSeekMs = 0;
                      });
                    }
                };
              }

              bool playResult = _vlcPlayer.Play();
              if (!playResult) {
                await Task.Delay(750);
                if (_vlcPlayer != null && !_disposed) {
                  playResult = _vlcPlayer.Play();
                }
              }
              Debug.WriteLine($"[MediaObject] VLC Play() returned: {playResult}");
              _vlcWasAbleToStart = playResult;

              if (!playResult) {
                OnErrorReceived?.Invoke(this, new MediaError() { Exception = new Exception("VLC Play() returned false — playback failed to start.") });
              } else if (_pendingResumeSeekMs > 0) {
                try { _vlcPlayer.SetPause(true); } catch { }
              }
            } catch (Exception e) {
              Debug.WriteLine($"[MediaObject] Play exception: {e}");
              OnErrorReceived?.Invoke(this, new MediaError() { Exception = e });
              PlaybackStopped?.Invoke(this, "OK");
            }
          } else {
            Debug.WriteLine($"[MediaObject] Play skipped. mediaPath empty={string.IsNullOrEmpty(mediaPath)}, state={PlaybackState}");
          }
        } catch (Exception e) {
          Debug.WriteLine($"[MediaObject] Outer play exception: {e}");
          OnErrorReceived?.Invoke(this, new MediaError() { Exception = e });
          PlaybackStopped?.Invoke(this, "ERR");
        }
      });
    }

    public void ChangeVideoStream(string soundPath, float width, int startTimeMs = 0, Dictionary<string, string>? httpHeaders = null, string? slaveAudioPath = null, bool isLiveStream = false) {
      Task.Run(async delegate {
        try {
          if (_vlcPlayer != null) {
            _soundPath = soundPath;
            _isLiveStream = isLiveStream;
            _lastVlcErrorMessage = null;
            _playbackReachedPlaying = false;
            _proxyOpenRetried = false;
            if (_isLiveStream) {
              startTimeMs = 0;
              slaveAudioPath = null;
            } else {
              startTimeMs = PrepareSabrResumeSeek(soundPath, startTimeMs);
            }
            if (!TryResolvePlaybackPath(ref soundPath))
            {
              return;
            }
            _soundPath = soundPath;
            var media = new Media(libVLC, soundPath, IsNetworkMediaPath(soundPath)
                     ? FromType.FromLocation : FromType.FromPath);
            
            if (_audioOnly) {
                  media.AddOption(":no-video");
              }
              if (!string.IsNullOrEmpty(slaveAudioPath)) {
                  media.AddOption($":input-slave={slaveAudioPath}");
              }

            if (soundPath.StartsWith("rtsp")) {
                media.AddOption(":network-caching=30");
                media.AddOption(":clock-jitter=0");
                media.AddOption(":drop-late-frames");
                media.AddOption(":skip-frames");
            } else if (_isLiveStream) {
                media.AddOption(":network-caching=3000");
                media.AddOption(":live-caching=3000");
                media.AddOption(":clock-jitter=0");
            } else if (YtDlpManager.IsSabrLocalFile(soundPath)) {
                media.AddOption(":file-caching=3000");
            } else if (YtDlpManager.IsSabrProxyUrl(soundPath)) {
                media.AddOption(":network-caching=5000");
            } else {
                media.AddOption(":network-caching=2000");
            }
            
            if (!_isLiveStream && startTimeMs > 0) {
                media.AddOption($":start-time={(startTimeMs / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            }

            string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
            ApplyHttpHeadersToMedia(media, httpHeaders, userAgent);

            // Pre-parsing omitted to avoid blocking or premature audio leakage
            
            MediaPlayer playerToStop = null;
            lock (_disposeLock) {
                if (_disposed || _isDisposing) {
                    media.Dispose();
                    return;
                }
                playerToStop = _vlcPlayer;
            }

            // Explicitly stop the previous media before assigning the new one to prevent VLC from deadlocking
            // Do NOT hold _disposeLock while stopping!
            if (playerToStop != null) {
                try { playerToStop.Stop(); } catch { }
                _bufferedWaveProvider?.ClearBuffer();
                await Task.Delay(250); // Allow LibVLC background thread to complete teardown
            }

            lock (_disposeLock) {
                if (_disposed || _isDisposing) {
                    media.Dispose();
                    return;
                }
                if (_vlcPlayer != null) {
                    _vlcPlayer.Media = media;
                    if (NeedsVideoCallbacks(soundPath, _audioOnly)) {
                        _vlcPlayer.SetVideoFormatCallbacks(VideoFormatSetup, null);
                        _vlcPlayer.SetVideoCallbacks(Lock, null, Display);
                    }
                }
            }

            long exactSeekMs = _isLiveStream ? 0 : startTimeMs;
            EventHandler<EventArgs> playingHandler = null;
            if (!_isLiveStream) {
              playingHandler = (s, e) => {
                  if (exactSeekMs > 0) {
                      Task.Run(async () => {
                          await Task.Delay(2000); // Bypass plugin load lag spike
                            if (_vlcPlayer != null && !_disposed) {
                                _vlcPlayer.Time = exactSeekMs;
                                _bufferedWaveProvider?.ClearBuffer();
                            }
                          exactSeekMs = 0;
                      });
                  }
                  if (_vlcPlayer != null) {
                      _vlcPlayer.Playing -= playingHandler;
                  }
              };
              _vlcPlayer.Playing += playingHandler;
            }

            bool playResult = _vlcPlayer.Play();
            if (!playResult) {
              await Task.Delay(750);
              if (!_disposed && _vlcPlayer != null) {
                playResult = _vlcPlayer.Play();
              }
            }
            if (!playResult) {
              OnErrorReceived?.Invoke(this, new MediaError() { Exception = new Exception("VLC Play() returned false after stream change.") });
            } else if (_pendingResumeSeekMs > 0) {
              try { _vlcPlayer.SetPause(true); } catch { }
            }
          }
        } catch (Exception e) { OnErrorReceived?.Invoke(this, new MediaError() { Exception = e }); }
      });
    }

    public static float AngleDir(Vector3 fwd, Vector3 targetDir, Vector3 up) {
      Vector3 perp = Vector3.Cross(fwd, targetDir);
      float dir = Vector3.Dot(perp, up);
      return dir;
    }

    private IntPtr Lock(IntPtr opaque, IntPtr planes) {
      try {
        if (_vlcBuffer != IntPtr.Zero) {
            Marshal.WriteIntPtr(planes, _vlcBuffer);
        }
        return IntPtr.Zero;
      } catch {
        return IntPtr.Zero;
      }
    }

    public void ResetVolume() {
      // No-op for VLC-only path; volume is managed through the VLC player directly.
    }

      private void DrainAudio(IntPtr data) {
      }

      private void FlushAudio(IntPtr data, long pts) {
          // Explicitly clear the buffer on flush so that stale audio from before a seek isn't played.
          _bufferedWaveProvider?.ClearBuffer();
      }

      private void ResumeAudio(IntPtr data, long pts) {
          _waveOut?.Play();
      }

      private void PauseAudio(IntPtr data, long pts) {
          _waveOut?.Pause();
      }

        private void PlayAudio(IntPtr data, IntPtr samples, uint count, long pts) {
            if (_bufferedWaveProvider != null && _waveFormat != null) {
                int bytes = (int)count * _waveFormat.BlockAlign;
                if (_audioCopyBuffer.Length < bytes) {
                    _audioCopyBuffer = new byte[bytes];
                }
                Marshal.Copy(samples, _audioCopyBuffer, 0, bytes);
                _bufferedWaveProvider.AddSamples(_audioCopyBuffer, 0, bytes);

                _audioVisualSampleBytes += bytes;
                if (_audioVisualSampleBytes >= 4096)
                {
                    _audioVisualSampleBytes = 0;
                    _parent.UpdateAudioVisuals(_audioCopyBuffer.AsSpan(0, bytes));
                }

                if (_waveOut != null) {
                    if (_waveOut.PlaybackState != PlaybackState.Playing) {
                        // Wait until we have a healthy 300ms cushion before starting audio playback
                        if (_bufferedWaveProvider.BufferedDuration.TotalMilliseconds > 300) {
                            _waveOut.Play();
                        }
                    }
                }
            }
        }

      private void Display(IntPtr opaque, IntPtr picture) {
        lock (_disposeLock) {
            if (_disposed) return;
            try {
              lock (_parent.FrameLock) {
                if (Generation != _parent.CurrentGeneration) return; // stale stream superseded by a newer video drop frame
                int totalBytes = (int)(_pitch * _lines);
                if (_parent.LastFrame.Length != totalBytes) {
                    _parent.LastFrame = new byte[totalBytes];
                }
                Marshal.Copy(_vlcBuffer, _parent.LastFrame, 0, totalBytes);
                
                unsafe {
                    fixed (byte* ptr = _parent.LastFrame) {
                        for (int i = 3; i < totalBytes; i += 4) {
                            ptr[i] = 255;
                        }
                    }
                }
                
                _parent.LastFrameWidth = (int)(_pitch / _bytePerPixel);
                _parent.LastFrameHeight = (int)_lines;
                // Use VLC's decoded frame size, not track metadata. Metadata can be
                // slightly smaller and incorrectly crop the bottom via UV scaling.
                _parent.LastFrameTrueWidth = (int)_width;
                _parent.LastFrameTrueHeight = (int)_height;
                _parent.LastFrameCount++;
              }

              TryApplyPendingSabrResumeSeek();
            } catch (Exception ex) {
                Debug.WriteLine($"[MediaObject] Display error: {ex}");
            }
        }
      }

      private uint VideoFormatSetup(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines) {
        byte[] rv32 = System.Text.Encoding.ASCII.GetBytes("RV32");
        Marshal.Copy(rv32, 0, chroma, 4);
        
        _width = width;
        _height = height;
        _pitch = Align(_width * _bytePerPixel);
        _lines = Align(_height);
        
        pitches = _pitch;
        lines = _lines;

        if (_parent != null) {
            lock (_parent.FrameLock) {
                _parent.LastFrameTrueWidth = (int)_width;
                _parent.LastFrameTrueHeight = (int)_height;
            }
        }
        
        lock (_disposeLock) {
          if (!_disposed) {
            if (_vlcMappedViewAccessor != null) {
              _vlcMappedViewAccessor.Dispose();
            }
            if (_vlcMappedFile != null) {
              _vlcMappedFile.Dispose();
            }
            _vlcMappedFile = MemoryMappedFile.CreateNew(null, _pitch * _lines);
            _vlcMappedViewAccessor = _vlcMappedFile.CreateViewAccessor();
            _vlcBuffer = _vlcMappedViewAccessor.SafeMemoryMappedViewHandle.DangerousGetHandle();
          }
        }
        
        return 1;
      }

    public void Dispose() {
      MediaPlayer playerToStop = null;
      LibVLC libVlcToDispose = null;

      lock (_disposeLock) {
          if (_disposed || _isDisposing) {
            return;
          }
          _isDisposing = true;
          
          playerToStop = _vlcPlayer;
          libVlcToDispose = libVLC;
      }

      if (_waveOut != null) {
          try { _waveOut.Stop(); } catch { }
      }

      if (playerToStop != null) {
          PlaybackStopped?.Invoke(this, "OK");
          try { playerToStop.Stop(); } catch { }
          try { playerToStop.Dispose(); } catch { }
      }
      if (libVlcToDispose != null) {
          try { libVlcToDispose.Dispose(); } catch { }
      }

      lock (_disposeLock) {
          if (_disposed) return;
          _disposed = true;
          _pendingResumeSeekMs = 0;
          _parent.OnCleanupTime -= _parent_OnCleanupTime;
          
          _vlcPlayer = null;
          libVLC = null;

          if (_vlcMappedViewAccessor != null) {
              _vlcMappedViewAccessor.Dispose();
              _vlcMappedViewAccessor = null;
          }
          if (_vlcMappedFile != null) {
              _vlcMappedFile.Dispose();
              _vlcMappedFile = null;
          }
          _vlcBuffer = IntPtr.Zero;

          if (_waveOut != null) {
              _waveOut.Stop();
              _waveOut.Dispose();
              _waveOut = null;
          }
      }
    }

    private void TryInitSpatialAudioOutput(ISampleProvider sampleProvider, int latencyMs)
    {
        try
        {
            var wasapi = new WasapiOut(AudioClientShareMode.Shared, latencyMs);
            wasapi.Init(sampleProvider);
            _waveOut = wasapi;
        }
        catch (Exception ex) when (ex is InvalidCastException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine($"[MediaObject] WasapiOut unavailable ({ex.GetType().Name}), using WaveOutEvent.");
            var waveOut = new WaveOutEvent();
            waveOut.Init(sampleProvider);
            _waveOut = waveOut;
        }
    }
  }
}






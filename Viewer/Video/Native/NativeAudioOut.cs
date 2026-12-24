using System.Runtime.InteropServices;
using Vortice.Multimedia;
using Vortice.XAudio2;

namespace Viewer.Video.Native;

/// <summary>
/// 音声の出力（XAudio2）。48kHz・ステレオ・float の PCM を受け取って鳴らす。
/// 再生した量（<see cref="PlayedSeconds"/>）が、映像を合わせる基準の時計になる。
/// すべてプレーヤーのスレッドから呼ぶ。
/// </summary>
internal sealed class NativeAudioOut : IDisposable
{
    public const int Rate = 48000;
    public const int Channels = 2;
    /// <summary>XAudio2 に同時に預けておくバッファーの上限（XAudio2 自体の上限は 64）。</summary>
    private const int MaxQueued = 24;

    private IXAudio2? _xa;
    private IXAudio2MasteringVoice? _master;
    private IXAudio2SourceVoice? _voice;
    private readonly Queue<IntPtr> _submitted = new();
    private long _submittedFrames;
    private float _volume = 1;
    private bool _muted;
    private bool _started;

    /// <summary>音声を出せるか（出力デバイスが無いなどで使えないときは false）。</summary>
    public bool Available => _voice != null;

    public NativeAudioOut()
    {
        try
        {
            _xa = XAudio2.XAudio2Create();
            _master = _xa.CreateMasteringVoice();
            CreateVoice();
        }
        catch
        {
            DisposeAll();
        }
    }

    private void CreateVoice()
    {
        _voice = _xa!.CreateSourceVoice(WaveFormat.CreateIeeeFloatWaveFormat(Rate, Channels));
        _voice.SetVolume(_muted ? 0 : _volume);
        _submittedFrames = 0;
        _started = false;
    }

    /// <summary>預けた音声を捨て、再生量を 0 に戻す（シークや読み込みのとき）。</summary>
    public void Reset()
    {
        if (_xa == null) return;
        try
        {
            if (_voice != null)
            {
                _voice.Stop();
                _voice.FlushSourceBuffers();
                _voice.DestroyVoice();
                _voice.Dispose();
                _voice = null;
            }
            FreeAll();
            CreateVoice();
        }
        catch
        {
            DisposeAll();
        }
    }

    public void SetVolume(double volume, bool muted)
    {
        _volume = (float)Math.Clamp(volume, 0, 1);
        _muted = muted;
        try { _voice?.SetVolume(_muted ? 0 : _volume); } catch { /* デバイスが消えた */ }
    }

    public void Start()
    {
        if (_voice == null || _started) return;
        try { _voice.Start(); _started = true; } catch { DisposeAll(); }
    }

    public void Stop()
    {
        if (_voice == null || !_started) return;
        try { _voice.Stop(); } catch { /* デバイスが消えた */ }
        _started = false;
    }

    /// <summary>再生し終えたバッファーを解放し、いま預けてある数を返す。</summary>
    private int Collect()
    {
        if (_voice == null) return 0;
        int queued;
        try { queued = (int)_voice.State.BuffersQueued; } catch { DisposeAll(); return 0; }
        while (_submitted.Count > queued) Marshal.FreeHGlobal(_submitted.Dequeue());
        return queued;
    }

    /// <summary>まだ預けられるか。</summary>
    public bool CanSubmit => _voice != null && Collect() < MaxQueued;

    /// <summary>PCM（左右交互の float）を預ける。</summary>
    public void Submit(ReadOnlySpan<float> samples)
    {
        if (_voice == null || samples.Length < Channels) return;
        var bytes = samples.Length * sizeof(float);
        var mem = Marshal.AllocHGlobal(bytes);
        unsafe { samples.CopyTo(new Span<float>((void*)mem, samples.Length)); }
        try
        {
            _voice.SubmitSourceBuffer(new AudioBuffer(mem, (uint)bytes, BufferFlags.None));
            _submitted.Enqueue(mem);
            _submittedFrames += samples.Length / Channels;
        }
        catch
        {
            Marshal.FreeHGlobal(mem);
            DisposeAll();
        }
    }

    /// <summary>最後の <see cref="Reset"/> から実際に鳴らした量（秒）。</summary>
    public double PlayedSeconds
    {
        get
        {
            if (_voice == null) return 0;
            try { return (double)_voice.State.SamplesPlayed / Rate; } catch { DisposeAll(); return 0; }
        }
    }

    /// <summary>最後の <see cref="Reset"/> から預けた量（秒）。無音で埋めた分も含む。</summary>
    public double SubmittedSeconds => (double)_submittedFrames / Rate;

    /// <summary>預けてあって、まだ鳴らしていない量（秒）。</summary>
    public double BufferedSeconds
    {
        get
        {
            if (_voice == null) return 0;
            try { return Math.Max(0, (_submittedFrames - (double)_voice.State.SamplesPlayed) / Rate); }
            catch { DisposeAll(); return 0; }
        }
    }

    private void FreeAll()
    {
        while (_submitted.Count > 0) Marshal.FreeHGlobal(_submitted.Dequeue());
    }

    private void DisposeAll()
    {
        try { _voice?.DestroyVoice(); _voice?.Dispose(); } catch { }
        _voice = null;
        try { _master?.DestroyVoice(); _master?.Dispose(); } catch { }
        _master = null;
        try { _xa?.Dispose(); } catch { }
        _xa = null;
        FreeAll();
        _started = false;
    }

    public void Dispose() => DisposeAll();
}

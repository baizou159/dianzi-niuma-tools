using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ScreenRecorder.Services;

/// <summary>
/// 音频捕获服务
/// 负责系统声音 (WASAPI loopback) 和麦克风 (WaveInEvent) 的捕获
/// 通过回调将 PCM 数据传给 FFmpeg 管道
/// </summary>
public class AudioCaptureService : IDisposable
{
    private WasapiCapture _systemAudioCapture;
    private WaveInEvent _micCapture;
    private readonly bool _recordSystemAudio;
    private readonly bool _recordMicrophone;

    private WaveFormat _systemAudioFormat;
    private int _systemSampleRate = 48000;

    /// <summary>系统声音数据回调</summary>
    public Action<byte[]> OnSystemAudioData;

    /// <summary>麦克风数据回调</summary>
    public Action<byte[]> OnMicAudioData;

    public int SystemSampleRate => _systemSampleRate;

    /// <summary>麦克风是否实际在录制（设备打开失败时为 false，即使勾选了麦克风）</summary>
    public bool MicAvailable { get; private set; }

    /// <summary>
    /// 构造音频捕获服务
    /// </summary>
    public AudioCaptureService(bool recordSystemAudio, bool recordMicrophone)
    {
        _recordSystemAudio = recordSystemAudio;
        _recordMicrophone = recordMicrophone;
    }

    /// <summary>
    /// 启动音频捕获
    /// </summary>
    public void Start()
    {
        if (_recordSystemAudio)
        {
            StartSystemAudio();
        }
        if (_recordMicrophone)
        {
            StartMicrophone();
        }
    }

    /// <summary>
    /// 启动系统声音捕获（WASAPI loopback）
    /// </summary>
    private void StartSystemAudio()
    {
        Console.WriteLine("[音频] 枚举音频设备...");
        var enumerator = new MMDeviceEnumerator();
        var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
        Console.WriteLine("[音频] 默认播放设备已获取");

        _systemAudioCapture = new WasapiLoopbackCapture(defaultDevice);
        _systemAudioFormat = _systemAudioCapture.WaveFormat;
        _systemSampleRate = _systemAudioFormat.SampleRate;

        Console.WriteLine($"[音频] 系统声音: {_systemAudioFormat.SampleRate}Hz, {_systemAudioFormat.Channels}ch, {_systemAudioFormat.BitsPerSample}bit");

        _systemAudioCapture.DataAvailable += (s, e) =>
        {
            if (e.BytesRecorded > 0)
            {
                var data = new byte[e.BytesRecorded];
                Array.Copy(e.Buffer, data, e.BytesRecorded);
                OnSystemAudioData?.Invoke(data);
            }
        };

        _systemAudioCapture.StartRecording();
        Console.WriteLine("[音频] 系统声 StartRecording 已返回");
    }

    /// <summary>
    /// 启动麦克风捕获（WaveInEvent）
    /// 失败时优雅降级为「无麦克风」，不让整个录制失败：
    /// 常见原因：设备被其他应用独占占用、Windows 麦克风隐私设置未放行、
    /// 英特尔智音等智能声卡驱动对 winmm 旧接口兼容性差。
    /// </summary>
    private void StartMicrophone()
    {
        try
        {
            // 麦克风使用 16bit 48kHz 立体声，匹配 FFmpeg 的 s16le 输入格式
            var waveFormat = new WaveFormat(48000, 16, 2);
            _micCapture = new WaveInEvent();
            _micCapture.WaveFormat = waveFormat;
            _micCapture.BufferMilliseconds = 10;

            Console.WriteLine($"[音频] 麦克风: {waveFormat.SampleRate}Hz, {waveFormat.Channels}ch, {waveFormat.BitsPerSample}bit");

            _micCapture.DataAvailable += (s, e) =>
            {
                if (e.BytesRecorded > 0)
                {
                    var data = new byte[e.BytesRecorded];
                    Array.Copy(e.Buffer, data, e.BytesRecorded);
                    OnMicAudioData?.Invoke(data);
                }
            };

            _micCapture.StartRecording();
            MicAvailable = true;
            Console.WriteLine("[音频] 麦克风 StartRecording 已返回");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[音频] 麦克风启动失败，本次按无麦克风继续: {ex.Message}");
            try { _micCapture?.Dispose(); } catch { }
            _micCapture = null;
            MicAvailable = false;
        }
    }

    /// <summary>
    /// 停止所有捕获
    /// </summary>
    public void Stop()
    {
        try { _systemAudioCapture?.StopRecording(); } catch { }
        try { _micCapture?.StopRecording(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        _systemAudioCapture?.Dispose();
        _micCapture?.Dispose();
    }
}

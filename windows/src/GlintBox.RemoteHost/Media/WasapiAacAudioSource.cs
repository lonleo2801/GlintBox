using System.Runtime.InteropServices;
using NAudio.Wave;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace GlintBox.RemoteHost.Media;

public sealed class MfAacEncoder : IDisposable
{
    private static readonly Guid ClsidAacMftEncoder = new("93AF0C51-2275-45D2-A35B-F2BA21CAED00");
    private static readonly Guid IidImfTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");
    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const uint ClsctxInprocServer = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMftOutputDataBuffer
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    private readonly object _lock = new();
    private IMFTransform? _encoder;
    private bool _mfStarted;
    private bool _outputProvidesSamples;
    private int _outputMinBufferSize = 8192;
    private bool _disposed;

    // 48 kHz Stereo AAC-LC AudioSpecificConfig = { 0x11, 0x90 }
    public byte[] AudioSpecificConfig { get; } = { 0x11, 0x90 };
    public int SampleRate => 48000;
    public int Channels => 2;

    public void Initialize(int bitrate = 128000)
    {
        lock (_lock)
        {
            if (!_mfStarted)
            {
                MediaFactory.MFStartup();
                _mfStarted = true;
            }

            if (_encoder is not null) return;

            var clsid = ClsidAacMftEncoder;
            var iid = IidImfTransform;
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iid, out var ptr);
            Marshal.ThrowExceptionForHR(hr);
            _encoder = new IMFTransform(ptr);

            using var inType = MediaFactory.MFCreateMediaType();
            inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            inType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Pcm);
            inType.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16u);
            inType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, 48000u);
            inType.Set(MediaTypeAttributeKeys.AudioNumChannels, 2u);
            inType.Set(MediaTypeAttributeKeys.AudioBlockAlignment, 4u);
            inType.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, 48000u * 4u);
            _encoder.SetInputType(0, inType, 0);

            using var outType = MediaFactory.MFCreateMediaType();
            outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            outType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Aac);
            outType.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16u);
            outType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, 48000u);
            outType.Set(MediaTypeAttributeKeys.AudioNumChannels, 2u);
            outType.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)(bitrate / 8));
            outType.Set(MediaTypeAttributeKeys.AacPayloadType, 0u); // Raw AAC frames (no ADTS)
            outType.Set(MediaTypeAttributeKeys.AacAudioProfileLevelIndication, 0x29u); // AAC-LC L2
            _encoder.SetOutputType(0, outType, 0);

            var outInfo = _encoder.GetOutputStreamInfo(0);
            const uint MftOutputStreamProvidesSamples = 0x00000100;
            const uint MftOutputStreamCanProvideSamples = 0x00000200;
            _outputProvidesSamples = ((uint)outInfo.Flags & MftOutputStreamProvidesSamples) != 0 &&
                                     ((uint)outInfo.Flags & MftOutputStreamCanProvideSamples) == 0;
            _outputMinBufferSize = Math.Max(8192, (int)outInfo.Size);

            _encoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _encoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
    }

    private unsafe int CallProcessOutputRaw(ref NativeMftOutputDataBuffer outBuf, out uint status)
    {
        var vtable = *(IntPtr**)_encoder!.NativePointer;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, NativeMftOutputDataBuffer*, uint*, int>)vtable[25];
        uint st = 0;
        fixed (NativeMftOutputDataBuffer* pBuf = &outBuf)
        {
            var hr = fn(_encoder.NativePointer, 0u, 1u, pBuf, &st);
            status = st;
            return hr;
        }
    }

    public List<byte[]> EncodePcm16Stereo48k(byte[] pcmBytes, int count, long ptsUs)
    {
        var results = new List<byte[]>();
        if (count <= 0) return results;

        lock (_lock)
        {
            if (_disposed || _encoder is null) return results;

            using var sample = MediaFactory.MFCreateSample();
            using var buf = MediaFactory.MFCreateMemoryBuffer(count);
            buf.Lock(out var ptr, out _, out _);
            try
            {
                Marshal.Copy(pcmBytes, 0, ptr, count);
            }
            finally
            {
                buf.Unlock();
            }
            buf.CurrentLength = count;
            sample.AddBuffer(buf);
            sample.SampleTime = ptsUs * 10;
            sample.SampleDuration = (long)count * 10_000_000L / (48000 * 4);

            _encoder.ProcessInput(0, sample, 0);

            while (true)
            {
                IMFSample? allocSample = null;
                IMFMediaBuffer? allocBuf = null;
                if (!_outputProvidesSamples)
                {
                    allocSample = MediaFactory.MFCreateSample();
                    allocBuf = MediaFactory.MFCreateMemoryBuffer(_outputMinBufferSize);
                    allocSample.AddBuffer(allocBuf);
                }

                var outData = new NativeMftOutputDataBuffer
                {
                    dwStreamID = 0,
                    pSample = allocSample?.NativePointer ?? IntPtr.Zero,
                    dwStatus = 0,
                    pEvents = IntPtr.Zero
                };

                IMFSample? mftOwnedSample = null;
                try
                {
                    var hr = CallProcessOutputRaw(ref outData, out _);
                    if (outData.pEvents != IntPtr.Zero)
                    {
                        Marshal.Release(outData.pEvents);
                        outData.pEvents = IntPtr.Zero;
                    }

                    if (hr == MfETransformNeedMoreInput || hr < 0 || outData.pSample == IntPtr.Zero)
                    {
                        break;
                    }

                    bool isMftAllocated = allocSample is null || outData.pSample != allocSample.NativePointer;
                    if (isMftAllocated)
                    {
                        mftOwnedSample = new IMFSample(outData.pSample);
                    }

                    var activeSample = mftOwnedSample ?? allocSample;
                    if (activeSample is not null)
                    {
                        using var outBuf = activeSample.ConvertToContiguousBuffer();
                        outBuf.Lock(out var pData, out _, out var curLen);
                        try
                        {
                            if (curLen > 0)
                            {
                                var au = new byte[curLen];
                                Marshal.Copy(pData, au, 0, curLen);
                                results.Add(au);
                            }
                        }
                        finally
                        {
                            outBuf.Unlock();
                        }
                    }
                }
                finally
                {
                    if (outData.pEvents != IntPtr.Zero)
                    {
                        Marshal.Release(outData.pEvents);
                    }
                    mftOwnedSample?.Dispose();
                    allocBuf?.Dispose();
                    allocSample?.Dispose();
                }
            }
        }
        return results;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_encoder is not null)
            {
                try { _encoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
                try { _encoder.Dispose(); } catch { }
                _encoder = null;
            }
            if (_mfStarted)
            {
                try { MediaFactory.MFShutdown(); } catch { }
                _mfStarted = false;
            }
        }
    }
}

public sealed class WasapiAacAudioSource : IDisposable
{
    private const int ChunkBytes = 4096; // 1024 samples * 2 channels * 2 bytes @ 48kHz (~21.3ms)
    private readonly object _lock = new();
    private WasapiLoopbackCapture? _capture;
    private MfAacEncoder? _aacEncoder;
    private readonly List<byte> _pcmAccumulator = new(16384);
    private long _lastNonSilentMs;
    private bool _disposed;

    public bool Muted { get; set; }
    public byte[] AudioSpecificConfig => _aacEncoder?.AudioSpecificConfig ?? new byte[] { 0x11, 0x90 };
    public event Action<byte[], long>? AacFrameReady;

    public bool TryStart(out string? error)
    {
        error = null;
        try
        {
            _aacEncoder = new MfAacEncoder();
            _aacEncoder.Initialize(128000);

            _capture = new WasapiLoopbackCapture();
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += (_, _) => { };
            _lastNonSilentMs = Environment.TickCount64;
            _capture.StartRecording();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Stop();
            return false;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        try
        {
            if (_disposed || Muted || e.BytesRecorded <= 0 || _capture is null || _aacEncoder is null) return;

            var srcFmt = _capture.WaveFormat;
            var pcm48k = ConvertTo48kStereoPcm16(e.Buffer, e.BytesRecorded, srcFmt);
            if (pcm48k.Length == 0) return;

            var nowMs = Environment.TickCount64;
            if (!IsSilentPcm16(pcm48k))
            {
                _lastNonSilentMs = nowMs;
            }
            else if (nowMs - _lastNonSilentMs > 500)
            {
                // Silence gate: don't consume bandwidth when nothing is playing
                return;
            }

            List<(byte[] Data, long PtsUs)>? encodedList = null;
            lock (_lock)
            {
                if (_disposed || _aacEncoder is null) return;
                _pcmAccumulator.AddRange(pcm48k);
                while (_pcmAccumulator.Count >= ChunkBytes)
                {
                    var chunk = _pcmAccumulator.GetRange(0, ChunkBytes).ToArray();
                    _pcmAccumulator.RemoveRange(0, ChunkBytes);
                    var ptsUs = nowMs * 1000L;
                    var aus = _aacEncoder.EncodePcm16Stereo48k(chunk, ChunkBytes, ptsUs);
                    if (aus.Count > 0)
                    {
                        encodedList ??= new List<(byte[], long)>();
                        foreach (var au in aus) encodedList.Add((au, ptsUs));
                    }
                }
            }

            if (encodedList is not null)
            {
                foreach (var item in encodedList)
                {
                    AacFrameReady?.Invoke(item.Data, item.PtsUs);
                }
            }
        }
        catch
        {
        }
    }

    private static bool IsSilentPcm16(byte[] pcm)
    {
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            if (sample is > 32 or < -32) return false;
        }
        return true;
    }

    private static byte[] ConvertTo48kStereoPcm16(byte[] buffer, int bytesRecorded, WaveFormat fmt)
    {
        var srcChannels = Math.Max(1, fmt.Channels);
        var srcRate = Math.Max(8000, fmt.SampleRate);
        int srcFrames;
        float[] floats;

        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            srcFrames = bytesRecorded / (4 * srcChannels);
            floats = new float[srcFrames * 2];
            for (var i = 0; i < srcFrames; i++)
            {
                var off = i * srcChannels * 4;
                var l = BitConverter.ToSingle(buffer, off);
                var r = srcChannels >= 2 ? BitConverter.ToSingle(buffer, off + 4) : l;
                floats[i * 2] = l;
                floats[i * 2 + 1] = r;
            }
        }
        else if (fmt.BitsPerSample == 16)
        {
            srcFrames = bytesRecorded / (2 * srcChannels);
            floats = new float[srcFrames * 2];
            for (var i = 0; i < srcFrames; i++)
            {
                var off = i * srcChannels * 2;
                var l = BitConverter.ToInt16(buffer, off) / 32768f;
                var r = srcChannels >= 2 ? BitConverter.ToInt16(buffer, off + 2) / 32768f : l;
                floats[i * 2] = l;
                floats[i * 2 + 1] = r;
            }
        }
        else
        {
            return Array.Empty<byte>();
        }

        if (srcFrames == 0) return Array.Empty<byte>();

        if (srcRate == 48000)
        {
            var exactOut = new byte[srcFrames * 4];
            for (var i = 0; i < srcFrames * 2; i++)
            {
                var s = (short)Math.Clamp(floats[i] * 32767f, -32768f, 32767f);
                exactOut[i * 2] = (byte)(s & 0xFF);
                exactOut[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            return exactOut;
        }

        var dstFrames = Math.Max(1, (int)Math.Round(srcFrames * 48000.0 / srcRate));
        var dst = new byte[dstFrames * 4];
        for (var i = 0; i < dstFrames; i++)
        {
            var srcPos = i * (double)(srcFrames - 1) / Math.Max(1, dstFrames - 1);
            var idx0 = (int)Math.Floor(srcPos);
            var idx1 = Math.Min(srcFrames - 1, idx0 + 1);
            var frac = (float)(srcPos - idx0);

            var l = floats[idx0 * 2] * (1f - frac) + floats[idx1 * 2] * frac;
            var r = floats[idx0 * 2 + 1] * (1f - frac) + floats[idx1 * 2 + 1] * frac;
            var sl = (short)Math.Clamp(l * 32767f, -32768f, 32767f);
            var sr = (short)Math.Clamp(r * 32767f, -32768f, 32767f);
            dst[i * 4] = (byte)(sl & 0xFF);
            dst[i * 4 + 1] = (byte)((sl >> 8) & 0xFF);
            dst[i * 4 + 2] = (byte)(sr & 0xFF);
            dst[i * 4 + 3] = (byte)((sr >> 8) & 0xFF);
        }
        return dst;
    }

    public void Stop()
    {
        var cap = _capture;
        _capture = null;
        if (cap is not null)
        {
            try { cap.DataAvailable -= OnDataAvailable; } catch { }
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }
        lock (_lock)
        {
            _pcmAccumulator.Clear();
            _aacEncoder?.Dispose();
            _aacEncoder = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}

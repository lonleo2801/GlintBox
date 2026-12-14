using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Vortice.MediaFoundation;

namespace GlintBox.Remote.Client.Media;

public sealed class MfAacDecoderPlayer : IDisposable
{
    private static readonly Guid ClsidCmsAacDecMft = new("32D186A7-218F-4C75-8876-DD77273A8999");
    private static readonly Guid IidImfTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");

    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);
    private const uint ClsctxInprocServer = 0x1;

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMftOutputDataBuffer
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    private readonly object _lock = new();
    private IMFTransform? _decoder;
    private bool _mfStarted;
    private bool _outputProvidesSamples;
    private int _outputMinBufferSize = 32768;
    private bool _outputIsFloat;
    private int _outSampleRate = 48000;
    private int _outChannels = 2;

    private BufferedWaveProvider? _waveProvider;
    private WasapiOut? _wasapiOut;
    private bool _disposed;

    public bool Muted { get; set; }

    public void Configure(int sampleRate, int channels, byte[] audioSpecificConfig, bool enablePlayback = true)
    {
        lock (_lock)
        {
            if (_disposed) return;

            if (!_mfStarted)
            {
                MediaFactory.MFStartup();
                _mfStarted = true;
            }

            ReleaseAudioLocked();

            _outSampleRate = sampleRate > 0 ? sampleRate : 48000;
            _outChannels = channels is 1 or 2 ? channels : 2;
            var asc = audioSpecificConfig is { Length: > 0 } ? audioSpecificConfig : new byte[] { 0x11, 0x90 };

            var clsid = ClsidCmsAacDecMft;
            var iid = IidImfTransform;
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iid, out var ptr);
            Marshal.ThrowExceptionForHR(hr);
            _decoder = new IMFTransform(ptr);

            // HEAACWAVEINFO trailing bytes (12B) + AudioSpecificConfig for Raw AAC (AacPayloadType = 0)
            var userData = new byte[12 + asc.Length];
            userData[2] = 0xFE; // wAudioProfileLevelIndication = 0x00FE (unspecified AAC-LC)
            Buffer.BlockCopy(asc, 0, userData, 12, asc.Length);

            using var inType = MediaFactory.MFCreateMediaType();
            inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            inType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Aac);
            inType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)_outSampleRate);
            inType.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)_outChannels);
            inType.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16u);
            inType.Set(MediaTypeAttributeKeys.AacPayloadType, 0u);
            inType.SetBlob(MediaTypeAttributeKeys.UserData, userData);
            _decoder.SetInputType(0, inType, 0);

            SelectPcmOutputTypeLocked();

            _decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

            if (enablePlayback)
            {
                TryStartPlaybackLocked();
            }
        }
    }

    public List<byte[]> DecodeToPcm16(byte[] rawAacAu, long ptsUs, bool playToDevice = true)
    {
        var results = new List<byte[]>();
        if (rawAacAu.Length == 0) return results;

        byte[][]? toWrite = null;
        BufferedWaveProvider? provider = null;

        lock (_lock)
        {
            if (_disposed || _decoder is null) return results;

            using var sample = MediaFactory.MFCreateSample();
            using var buf = MediaFactory.MFCreateMemoryBuffer(rawAacAu.Length);
            buf.Lock(out var ptr, out _, out _);
            try
            {
                Marshal.Copy(rawAacAu, 0, ptr, rawAacAu.Length);
            }
            finally
            {
                buf.Unlock();
            }
            buf.CurrentLength = rawAacAu.Length;
            sample.AddBuffer(buf);
            sample.SampleTime = ptsUs * 10;

            _decoder.ProcessInput(0, sample, 0);
            DrainAudioOutputsLocked(results);

            if (playToDevice && !Muted && results.Count > 0 && _waveProvider is not null)
            {
                provider = _waveProvider;
                toWrite = results.ToArray();
            }
        }

        if (provider is not null && toWrite is not null)
        {
            foreach (var chunk in toWrite)
            {
                try { provider.AddSamples(chunk, 0, chunk.Length); } catch { }
            }
        }

        return results;
    }

    private void DrainAudioOutputsLocked(List<byte[]> results)
    {
        if (_decoder is null) return;

        for (var iter = 0; iter < 16; iter++)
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
            bool retryAfterStreamChange = false;
            try
            {
                var hr = CallProcessOutputRaw(ref outData, out _);
                if (outData.pEvents != IntPtr.Zero)
                {
                    Marshal.Release(outData.pEvents);
                    outData.pEvents = IntPtr.Zero;
                }

                if (hr == MfETransformStreamChange)
                {
                    SelectPcmOutputTypeLocked();
                    retryAfterStreamChange = true;
                }
                else if (hr == MfETransformNeedMoreInput || hr < 0 || outData.pSample == IntPtr.Zero)
                {
                    break;
                }
                else
                {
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
                                var raw = new byte[curLen];
                                Marshal.Copy(pData, raw, 0, curLen);
                                results.Add(_outputIsFloat ? ConvertFloatToPcm16(raw) : raw);
                            }
                        }
                        finally
                        {
                            outBuf.Unlock();
                        }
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

            if (retryAfterStreamChange)
            {
                continue;
            }
        }
    }

    private void SelectPcmOutputTypeLocked()
    {
        if (_decoder is null) return;

        IMFMediaType? fallbackFloat = null;
        for (var idx = 0; idx < 32; idx++)
        {
            IMFMediaType? avail;
            try { avail = _decoder.GetOutputAvailableType(0, idx); }
            catch { break; }
            if (avail is null) break;

            try
            {
                var subtype = avail.GetGUID(MediaTypeAttributeKeys.Subtype);
                if (subtype == AudioFormatGuids.Pcm)
                {
                    var bits = 16u;
                    try { bits = avail.GetUInt32(MediaTypeAttributeKeys.AudioBitsPerSample); } catch { }
                    if (bits == 16)
                    {
                        _decoder.SetOutputType(0, avail, 0);
                        _outputIsFloat = false;
                        ReadOutputAudioFormat(avail);
                        avail.Dispose();
                        fallbackFloat?.Dispose();
                        return;
                    }
                }
                else if (subtype == AudioFormatGuids.Float && fallbackFloat is null)
                {
                    fallbackFloat = avail;
                    continue;
                }
            }
            catch
            {
            }
            avail.Dispose();
        }

        if (fallbackFloat is not null)
        {
            using (fallbackFloat)
            {
                _decoder.SetOutputType(0, fallbackFloat, 0);
                _outputIsFloat = true;
                ReadOutputAudioFormat(fallbackFloat);
            }
        }
    }

    private void ReadOutputAudioFormat(IMFMediaType type)
    {
        try
        {
            var sr = (int)type.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond);
            if (sr > 0) _outSampleRate = sr;
            var ch = (int)type.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels);
            if (ch is 1 or 2) _outChannels = ch;
        }
        catch
        {
        }

        var outInfo = _decoder!.GetOutputStreamInfo(0);
        const uint MftOutputStreamProvidesSamples = 0x00000100;
        const uint MftOutputStreamCanProvideSamples = 0x00000200;
        _outputProvidesSamples = ((uint)outInfo.Flags & MftOutputStreamProvidesSamples) != 0 &&
                                 ((uint)outInfo.Flags & MftOutputStreamCanProvideSamples) == 0;
        _outputMinBufferSize = Math.Max(32768, (int)outInfo.Size);
    }

    private void TryStartPlaybackLocked()
    {
        try
        {
            var waveFmt = new WaveFormat(_outSampleRate, 16, _outChannels);
            _waveProvider = new BufferedWaveProvider(waveFmt)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(220)
            };
            _wasapiOut = new WasapiOut(AudioClientShareMode.Shared, 40);
            _wasapiOut.Init(_waveProvider);
            _wasapiOut.Play();
        }
        catch
        {
            try { _wasapiOut?.Dispose(); } catch { }
            _wasapiOut = null;
            _waveProvider = null;
        }
    }

    private static byte[] ConvertFloatToPcm16(byte[] floatBytes)
    {
        var samples = floatBytes.Length / 4;
        var dst = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var f = BitConverter.ToSingle(floatBytes, i * 4);
            var s = (short)Math.Clamp(f * 32767f, -32768f, 32767f);
            dst[i * 2] = (byte)(s & 0xFF);
            dst[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return dst;
    }

    private unsafe int CallProcessOutputRaw(ref NativeMftOutputDataBuffer outBuf, out uint status)
    {
        var vtable = *(IntPtr**)_decoder!.NativePointer;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, NativeMftOutputDataBuffer*, uint*, int>)vtable[25];
        uint st = 0;
        fixed (NativeMftOutputDataBuffer* pBuf = &outBuf)
        {
            var hr = fn(_decoder.NativePointer, 0u, 1u, pBuf, &st);
            status = st;
            return hr;
        }
    }

    private void ReleaseAudioLocked()
    {
        if (_wasapiOut is not null)
        {
            try { _wasapiOut.Stop(); } catch { }
            try { _wasapiOut.Dispose(); } catch { }
            _wasapiOut = null;
        }
        _waveProvider = null;

        if (_decoder is not null)
        {
            try { _decoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
            try { _decoder.Dispose(); } catch { }
            _decoder = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseAudioLocked();
            if (_mfStarted)
            {
                try { MediaFactory.MFShutdown(); } catch { }
                _mfStarted = false;
            }
        }
    }
}

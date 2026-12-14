using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace GlintBox.RemoteHost.Media;

public sealed class MfH264Encoder : IDisposable
{
    private static readonly Guid ClsidCmsH264EncoderMft = new("6CA50344-051A-4DED-9779-A43305165E35");
    private static readonly Guid IidImfTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");
    private static readonly Guid IidICodecApi = new("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA");

    private static readonly Guid VideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid VideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");

    private static readonly Guid CodecApiAvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    private static readonly Guid CodecApiCommonLowLatency = new("9D3ECD55-89E8-490A-970A-0C9548D5A56E");
    private static readonly Guid CodecApiRateControlMode = new("1C0608E9-370C-4710-8A58-CB6181C42423");
    private static readonly Guid CodecApiForceKeyFrame = new("398C1B98-8353-475A-9EF2-8F265D260345");
    private static readonly Guid CodecApiGopSize = new("95F31B26-95A4-41AA-9303-246A7FC6EEF1");
    private static readonly Guid CodecApiDefaultBPictureCount = new("8D390AAC-DC5C-4200-B57F-814D04BABAB2");
    private static readonly Guid CodecApiMeanBitRate = new("F7222374-2144-4815-B550-A37F8E12EE52");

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

    [DllImport("ole32.dll", EntryPoint = "VariantClear")]
    private static extern int VariantClear(ref VariantStruct pvarg);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VariantStruct
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public short boolVal;
        [FieldOffset(8)] public uint uintVal;
    }

    private delegate int SetValueDelegate(IntPtr self, ref Guid api, ref VariantStruct value);

    public readonly record struct EncodedFrame(byte[] AnnexBData, bool IsKeyframe, long PtsUs);

    private readonly object _lock = new();
    private IMFTransform? _encoder;
    private IntPtr _codecApiPtr;
    private bool _mfStarted;
    private bool _outputProvidesSamples;
    private int _outputMinBufferSize = 512 * 1024;
    private byte[]? _nv12Buffer;
    private byte[]? _cachedSps;
    private byte[]? _cachedPps;
    private bool _disposed;

    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public int TargetFps { get; private set; }
    public int BitrateKbps { get; private set; }

    public (int OutWidth, int OutHeight) Configure(int sourceWidth, int sourceHeight, int maxWidth = 1280, int fps = 30, int bitrateKbps = 4000)
    {
        lock (_lock)
        {
            if (!_mfStarted)
            {
                MediaFactory.MFStartup();
                _mfStarted = true;
            }

            var (outW, outH) = ComputeTargetDimensions(sourceWidth, sourceHeight, maxWidth);
            if (_encoder is not null && outW == OutputWidth && outH == OutputHeight && fps == TargetFps && bitrateKbps == BitrateKbps)
            {
                return (outW, outH);
            }

            ReleaseEncoderOnly();

            OutputWidth = outW;
            OutputHeight = outH;
            TargetFps = Math.Clamp(fps, 1, 60);
            BitrateKbps = Math.Clamp(bitrateKbps, 500, 20000);
            _cachedSps = null;
            _cachedPps = null;

            var clsid = ClsidCmsH264EncoderMft;
            var iid = IidImfTransform;
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iid, out var mftPtr);
            Marshal.ThrowExceptionForHR(hr);

            _encoder = new IMFTransform(mftPtr);
            var iidCodec = IidICodecApi;
            _ = Marshal.QueryInterface(mftPtr, in iidCodec, out _codecApiPtr);

            // Configure true 1-in-1-out low-latency encoding before setting media types
            var hrLl = SetCodecApiUInt32(CodecApiAvLowLatencyMode, 1);
            if (hrLl < 0) _ = SetCodecApiBool(CodecApiAvLowLatencyMode, true);
            _ = SetCodecApiBool(CodecApiCommonLowLatency, true);
            _ = SetCodecApiUInt32(CodecApiRateControlMode, 4); // LowDelayVBR
            _ = SetCodecApiUInt32(CodecApiDefaultBPictureCount, 0);
            _ = SetCodecApiUInt32(CodecApiGopSize, (uint)Math.Max(120, TargetFps * 10));

            using var outType = MediaFactory.MFCreateMediaType();
            outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            outType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatH264);
            outType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)(BitrateKbps * 1000));
            outType.Set(MediaTypeAttributeKeys.FrameRate, PackUInt32Pair((uint)TargetFps, 1u));
            outType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt32Pair((uint)OutputWidth, (uint)OutputHeight));
            outType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
            outType.Set(MediaTypeAttributeKeys.Mpeg2Profile, 66u); // Baseline profile = 0 B-frames, universal Android support
            _encoder.SetOutputType(0, outType, 0);

            using var inType = MediaFactory.MFCreateMediaType();
            inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            inType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatNv12);
            inType.Set(MediaTypeAttributeKeys.FrameRate, PackUInt32Pair((uint)TargetFps, 1u));
            inType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt32Pair((uint)OutputWidth, (uint)OutputHeight));
            inType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
            inType.Set(MediaTypeAttributeKeys.PixelAspectRatio, PackUInt32Pair(1u, 1u));
            _encoder.SetInputType(0, inType, 0);

            var outInfo = _encoder.GetOutputStreamInfo(0);
            const uint MftOutputStreamProvidesSamples = 0x00000100;
            const uint MftOutputStreamCanProvideSamples = 0x00000200;
            _outputProvidesSamples = ((uint)outInfo.Flags & MftOutputStreamProvidesSamples) != 0 &&
                                     ((uint)outInfo.Flags & MftOutputStreamCanProvideSamples) == 0;
            _outputMinBufferSize = Math.Max(512 * 1024, (int)outInfo.Size);

            _encoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _encoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

            return (OutputWidth, OutputHeight);
        }
    }

    public bool TrySetBitrateDynamic(int bitrateKbps)
    {
        lock (_lock)
        {
            if (_disposed || _encoder is null || _codecApiPtr == IntPtr.Zero) return false;
            var clamped = Math.Clamp(bitrateKbps, 500, 20000);
            if (clamped == BitrateKbps) return true;
            var hr = SetCodecApiUInt32(CodecApiMeanBitRate, (uint)(clamped * 1000));
            if (hr >= 0)
            {
                BitrateKbps = clamped;
                return true;
            }
            return false;
        }
    }

    public static (int OutWidth, int OutHeight) ComputeTargetDimensions(int srcW, int srcH, int maxWidth)
    {
        srcW = Math.Max(64, srcW);
        srcH = Math.Max(64, srcH);
        double scale = (maxWidth > 0 && srcW > maxWidth) ? (double)maxWidth / srcW : 1.0;
        var w = Math.Max(64, ((int)(srcW * scale)) & ~3);
        var h = Math.Max(64, ((int)(srcH * scale)) & ~1);
        return (w, h);
    }

    public List<EncodedFrame> EncodeBgraFrame(byte[] bgra, int srcWidth, int srcHeight, long ptsUs, bool forceKeyframe)
    {
        lock (_lock)
        {
            if (_disposed || _encoder is null) return new List<EncodedFrame>();

            if (forceKeyframe)
            {
                SetCodecApiUInt32(CodecApiForceKeyFrame, 1);
            }

            var nv12Size = OutputWidth * OutputHeight * 3 / 2;
            if (_nv12Buffer is null || _nv12Buffer.Length != nv12Size)
            {
                _nv12Buffer = new byte[nv12Size];
            }
            ConvertAndScaleBgraToNv12(bgra, srcWidth, srcHeight, _nv12Buffer, OutputWidth, OutputHeight);

            using var sample = MediaFactory.MFCreateSample();
            using var memBuf = MediaFactory.MFCreateMemoryBuffer(nv12Size);
            memBuf.Lock(out var ptr, out _, out _);
            try
            {
                Marshal.Copy(_nv12Buffer, 0, ptr, nv12Size);
            }
            finally
            {
                memBuf.Unlock();
            }
            memBuf.CurrentLength = nv12Size;
            sample.AddBuffer(memBuf);
            sample.SampleTime = ptsUs * 10; // 100-ns units
            sample.SampleDuration = 10_000_000L / Math.Max(1, TargetFps);

            _encoder.ProcessInput(0, sample, 0);

            var outputs = new List<EncodedFrame>();
            DrainOutputs(outputs, ptsUs);
            return outputs;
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

    private void DrainOutputs(List<EncodedFrame> outputs, long fallbackPtsUs)
    {
        if (_encoder is null) return;

        while (true)
        {
            IMFSample? allocatedSample = null;
            IMFMediaBuffer? allocatedBuf = null;
            if (!_outputProvidesSamples)
            {
                allocatedSample = MediaFactory.MFCreateSample();
                allocatedBuf = MediaFactory.MFCreateMemoryBuffer(_outputMinBufferSize);
                allocatedSample.AddBuffer(allocatedBuf);
            }

            var outData = new NativeMftOutputDataBuffer
            {
                dwStreamID = 0,
                pSample = allocatedSample?.NativePointer ?? IntPtr.Zero,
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

                bool isMftAllocated = allocatedSample is null || outData.pSample != allocatedSample.NativePointer;
                if (isMftAllocated)
                {
                    mftOwnedSample = new IMFSample(outData.pSample);
                }

                var activeSample = mftOwnedSample ?? allocatedSample;
                if (activeSample is not null)
                {
                    using var buf = activeSample.ConvertToContiguousBuffer();
                    buf.Lock(out var pData, out _, out var curLen);
                    try
                    {
                        if (curLen > 0)
                        {
                            var raw = new byte[curLen];
                            Marshal.Copy(pData, raw, 0, curLen);
                            var outPtsUs = activeSample.SampleTime > 0 ? activeSample.SampleTime / 10 : fallbackPtsUs;
                            var processed = NormalizeAnnexBAndDetectKeyframe(raw, out var isKey);
                            outputs.Add(new EncodedFrame(processed, isKey, outPtsUs));
                        }
                    }
                    finally
                    {
                        buf.Unlock();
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
                allocatedBuf?.Dispose();
                allocatedSample?.Dispose();
            }
        }
    }

    private byte[] NormalizeAnnexBAndDetectKeyframe(byte[] raw, out bool isKeyframe)
    {
        var hasSps = false;
        var hasPps = false;
        var hasIdr = false;

        foreach (var nal in SplitAnnexBNalus(raw))
        {
            if (nal.Length == 0) continue;
            var nalType = nal[0] & 0x1F;
            if (nalType == 7)
            {
                hasSps = true;
                _cachedSps = nal.ToArray();
            }
            else if (nalType == 8)
            {
                hasPps = true;
                _cachedPps = nal.ToArray();
            }
            else if (nalType == 5)
            {
                hasIdr = true;
            }
        }

        isKeyframe = hasIdr || (hasSps && hasPps);
        if (!hasIdr || (hasSps && hasPps) || _cachedSps is null || _cachedPps is null)
        {
            return raw;
        }

        // Prepend cached SPS + PPS onto IDR keyframes so Android MediaCodec can always recover
        var withHeaders = new byte[4 + _cachedSps.Length + 4 + _cachedPps.Length + raw.Length];
        var offset = 0;
        WriteStartCodeAndNal(withHeaders, ref offset, _cachedSps);
        WriteStartCodeAndNal(withHeaders, ref offset, _cachedPps);
        Buffer.BlockCopy(raw, 0, withHeaders, offset, raw.Length);
        return withHeaders;
    }

    private static void WriteStartCodeAndNal(byte[] dst, ref int offset, byte[] nal)
    {
        dst[offset++] = 0;
        dst[offset++] = 0;
        dst[offset++] = 0;
        dst[offset++] = 1;
        Buffer.BlockCopy(nal, 0, dst, offset, nal.Length);
        offset += nal.Length;
    }

    public static List<byte[]> SplitAnnexBNalus(byte[] data)
    {
        var list = new List<byte[]>();
        var i = 0;
        var n = data.Length;
        var nalStart = -1;

        while (i < n)
        {
            var scLen = 0;
            if (i + 3 < n && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) scLen = 4;
            else if (i + 2 < n && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) scLen = 3;

            if (scLen > 0)
            {
                if (nalStart >= 0 && i > nalStart)
                {
                    var slice = new byte[i - nalStart];
                    Buffer.BlockCopy(data, nalStart, slice, 0, slice.Length);
                    list.Add(slice);
                }
                i += scLen;
                nalStart = i;
            }
            else
            {
                i++;
            }
        }

        if (nalStart >= 0 && n > nalStart)
        {
            var slice = new byte[n - nalStart];
            Buffer.BlockCopy(data, nalStart, slice, 0, slice.Length);
            list.Add(slice);
        }

        return list;
    }

    private static unsafe void ConvertAndScaleBgraToNv12(byte[] src, int srcW, int srcH, byte[] nv12, int dstW, int dstH)
    {
        var rowPairs = dstH >> 1;
        if (dstW >= 960 && rowPairs >= 64)
        {
            Parallel.For(0, rowPairs, yPair => ConvertRowPair(src, srcW, srcH, nv12, dstW, dstH, yPair));
        }
        else
        {
            for (var yPair = 0; yPair < rowPairs; yPair++)
            {
                ConvertRowPair(src, srcW, srcH, nv12, dstW, dstH, yPair);
            }
        }
    }

    private static unsafe void ConvertRowPair(byte[] src, int srcW, int srcH, byte[] nv12, int dstW, int dstH, int yPair)
    {
        var yPlaneSize = dstW * dstH;
        var srcStride = srcW * 4;
        var y0 = yPair << 1;
        var y1 = y0 + 1;
        var sy0 = (srcH == dstH) ? y0 : (int)((long)y0 * srcH / dstH);
        var sy1 = (srcH == dstH) ? y1 : (int)((long)y1 * srcH / dstH);
        var sameWidth = srcW == dstW;

        fixed (byte* pSrc = src)
        fixed (byte* pDst = nv12)
        {
            var srcRow0 = pSrc + (long)sy0 * srcStride;
            var srcRow1 = pSrc + (long)sy1 * srcStride;
            var yDst0 = pDst + (long)y0 * dstW;
            var yDst1 = pDst + (long)y1 * dstW;
            var uvDst = pDst + yPlaneSize + (long)yPair * dstW;

            for (var x = 0; x < dstW; x += 2)
            {
                var sx0 = sameWidth ? x : (int)((long)x * srcW / dstW);
                var sx1 = sameWidth ? (x + 1) : (int)((long)(x + 1) * srcW / dstW);

                var px00 = srcRow0 + (sx0 << 2);
                int b00 = px00[0], g00 = px00[1], r00 = px00[2];
                var yVal00 = ((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16;
                yDst0[x] = (byte)(yVal00 < 0 ? 0 : (yVal00 > 255 ? 255 : yVal00));

                var px01 = srcRow0 + (sx1 << 2);
                int b01 = px01[0], g01 = px01[1], r01 = px01[2];
                var yVal01 = ((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16;
                yDst0[x + 1] = (byte)(yVal01 < 0 ? 0 : (yVal01 > 255 ? 255 : yVal01));

                var px10 = srcRow1 + (sx0 << 2);
                int b10 = px10[0], g10 = px10[1], r10 = px10[2];
                var yVal10 = ((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16;
                yDst1[x] = (byte)(yVal10 < 0 ? 0 : (yVal10 > 255 ? 255 : yVal10));

                var px11 = srcRow1 + (sx1 << 2);
                int b11 = px11[0], g11 = px11[1], r11 = px11[2];
                var yVal11 = ((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16;
                yDst1[x + 1] = (byte)(yVal11 < 0 ? 0 : (yVal11 > 255 ? 255 : yVal11));

                var uVal = ((-38 * r00 - 74 * g00 + 112 * b00 + 128) >> 8) + 128;
                var vVal = ((112 * r00 - 94 * g00 - 18 * b00 + 128) >> 8) + 128;
                uvDst[x] = (byte)(uVal < 0 ? 0 : (uVal > 255 ? 255 : uVal));
                uvDst[x + 1] = (byte)(vVal < 0 ? 0 : (vVal > 255 ? 255 : vVal));
            }
        }
    }

    private unsafe int SetCodecApiBool(Guid api, bool value)
    {
        if (_codecApiPtr == IntPtr.Zero) return -1;
        var v = new VariantStruct { vt = 11 /* VT_BOOL */, boolVal = value ? (short)-1 : (short)0 };
        return SetCodecApiVariant(api, ref v);
    }

    private unsafe int SetCodecApiUInt32(Guid api, uint value)
    {
        if (_codecApiPtr == IntPtr.Zero) return -1;
        var v = new VariantStruct { vt = 19 /* VT_UI4 */, uintVal = value };
        return SetCodecApiVariant(api, ref v);
    }

    private unsafe int SetCodecApiVariant(Guid api, ref VariantStruct v)
    {
        try
        {
            var vtable = *(IntPtr**)_codecApiPtr;
            // ICodecAPI::SetValue is vtable slot 9 (IUnknown 0..2, IsSupported 3, IsModifiable 4, GetParameterRange 5, GetParameterValues 6, GetDefaultValue 7, GetValue 8, SetValue 9)
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, VariantStruct*, int>)vtable[9];
            fixed (VariantStruct* pv = &v)
            {
                return fn(_codecApiPtr, &api, pv);
            }
        }
        catch
        {
            return -1;
        }
    }

    private static ulong PackUInt32Pair(uint high, uint low) => ((ulong)high << 32) | low;

    private void ReleaseEncoderOnly()
    {
        if (_codecApiPtr != IntPtr.Zero)
        {
            Marshal.Release(_codecApiPtr);
            _codecApiPtr = IntPtr.Zero;
        }
        if (_encoder is not null)
        {
            try { _encoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
            try { _encoder.Dispose(); } catch { }
            _encoder = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseEncoderOnly();
            if (_mfStarted)
            {
                try { MediaFactory.MFShutdown(); } catch { }
                _mfStarted = false;
            }
        }
    }
}

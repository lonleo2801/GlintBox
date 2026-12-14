using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace GlintBox.Remote.Client.Media;

public sealed class MfH264Decoder : IDisposable
{
    public readonly record struct DecodedBgraFrame(byte[] Bgra, int Width, int Height);

    private static readonly Guid ClsidCmsH264DecoderMft = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid IidImfTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");
    private static readonly Guid IidICodecApi = new("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA");

    private static readonly Guid VideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid VideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid CodecApiAvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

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

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VariantStruct
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public short boolVal;
        [FieldOffset(8)] public uint uintVal;
    }

    private readonly object _lock = new();
    private IMFTransform? _decoder;
    private IntPtr _codecApiPtr;
    private bool _mfStarted;
    private bool _outputProvidesSamples;
    private int _outputMinBufferSize = 4 * 1024 * 1024;
    private int _expectedWidth = 1280;
    private int _expectedHeight = 720;
    private int _surfaceWidth = 1280;
    private int _surfaceHeight = 720;
    private int _cropX;
    private int _cropY;
    private int _cropWidth = 1280;
    private int _cropHeight = 720;
    private int _defaultStride = 1280;
    private bool _awaitingKeyframe = true;
    private byte[]? _rawNv12Scratch;
    private byte[]? _bgraScratch;
    private bool _disposed;

    public void Configure(int width, int height)
    {
        lock (_lock)
        {
            if (_disposed) return;

            if (!_mfStarted)
            {
                MediaFactory.MFStartup();
                _mfStarted = true;
            }

            _expectedWidth = Math.Max(64, width);
            _expectedHeight = Math.Max(64, height);
            _awaitingKeyframe = true;

            if (_decoder is not null &&
                _cropWidth == _expectedWidth &&
                _cropHeight == _expectedHeight)
            {
                try { _decoder.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero); } catch { }
                return;
            }

            ReleaseDecoderOnly();

            var clsid = ClsidCmsH264DecoderMft;
            var iid = IidImfTransform;
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iid, out var mftPtr);
            Marshal.ThrowExceptionForHR(hr);

            _decoder = new IMFTransform(mftPtr);
            var iidCodec = IidICodecApi;
            _ = Marshal.QueryInterface(mftPtr, in iidCodec, out _codecApiPtr);
            _ = SetCodecApiUInt32(CodecApiAvLowLatencyMode, 1);

            using var inType = MediaFactory.MFCreateMediaType();
            inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            inType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatH264);
            inType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt32Pair((uint)_expectedWidth, (uint)_expectedHeight));
            inType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
            _decoder.SetInputType(0, inType, 0);

            SelectNv12OutputTypeLocked();

            _decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
    }

    public List<DecodedBgraFrame> DecodeAnnexB(byte[] annexB, long ptsUs, bool isKeyframe)
    {
        var list = new List<DecodedBgraFrame>();
        if (annexB.Length == 0) return list;

        lock (_lock)
        {
            if (_disposed) return list;
            if (_decoder is null)
            {
                Configure(_expectedWidth, _expectedHeight);
            }
            if (_decoder is null) return list;

            if (_awaitingKeyframe)
            {
                if (!isKeyframe) return list;
                _awaitingKeyframe = false;
            }

            using var sample = MediaFactory.MFCreateSample();
            using var buf = MediaFactory.MFCreateMemoryBuffer(annexB.Length);
            buf.Lock(out var pIn, out _, out _);
            try
            {
                Marshal.Copy(annexB, 0, pIn, annexB.Length);
            }
            finally
            {
                buf.Unlock();
            }
            buf.CurrentLength = annexB.Length;
            sample.AddBuffer(buf);
            sample.SampleTime = ptsUs * 10;

            _decoder.ProcessInput(0, sample, 0);
            DrainOutputsLocked(list);
        }

        return list;
    }

    private void DrainOutputsLocked(List<DecodedBgraFrame> list)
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
                    SelectNv12OutputTypeLocked();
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
                                if (_rawNv12Scratch is null || _rawNv12Scratch.Length < curLen)
                                {
                                    _rawNv12Scratch = new byte[curLen];
                                }
                                Marshal.Copy(pData, _rawNv12Scratch, 0, curLen);

                                var outW = Math.Clamp(_cropWidth, 64, _surfaceWidth);
                                var outH = Math.Clamp(_cropHeight, 64, _surfaceHeight);
                                var stride = Math.Max(_surfaceWidth, Math.Abs(_defaultStride));
                                var needed = stride * _surfaceHeight + stride * (_surfaceHeight / 2);
                                if (curLen >= needed)
                                {
                                    var bgraLen = outW * outH * 4;
                                    byte[] dstBgra;
                                    if (list.Count == 0)
                                    {
                                        if (_bgraScratch is null || _bgraScratch.Length != bgraLen)
                                        {
                                            _bgraScratch = new byte[bgraLen];
                                        }
                                        dstBgra = _bgraScratch;
                                    }
                                    else
                                    {
                                        dstBgra = new byte[bgraLen];
                                    }
                                    ConvertNv12ToBgra32(
                                        _rawNv12Scratch,
                                        stride,
                                        _surfaceHeight,
                                        _cropX,
                                        _cropY,
                                        outW,
                                        outH,
                                        dstBgra);
                                    list.Add(new DecodedBgraFrame(dstBgra, outW, outH));
                                }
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

    private void SelectNv12OutputTypeLocked()
    {
        if (_decoder is null) return;

        for (var idx = 0; idx < 32; idx++)
        {
            IMFMediaType? avail;
            try
            {
                avail = _decoder.GetOutputAvailableType(0, idx);
            }
            catch
            {
                break;
            }
            if (avail is null) break;

            using (avail)
            {
                try
                {
                    var subtype = avail.GetGUID(MediaTypeAttributeKeys.Subtype);
                    if (subtype == VideoFormatNv12)
                    {
                        _decoder.SetOutputType(0, avail, 0);
                        using var curOut = _decoder.GetOutputCurrentType(0);
                        UpdateGeometryFromOutputType(curOut ?? avail);
                        var outInfo = _decoder.GetOutputStreamInfo(0);
                        const uint MftOutputStreamProvidesSamples = 0x00000100;
                        const uint MftOutputStreamCanProvideSamples = 0x00000200;
                        _outputProvidesSamples = ((uint)outInfo.Flags & MftOutputStreamProvidesSamples) != 0 &&
                                                 ((uint)outInfo.Flags & MftOutputStreamCanProvideSamples) == 0;
                        _outputMinBufferSize = Math.Max(4 * 1024 * 1024, (int)outInfo.Size);
                        return;
                    }
                }
                catch
                {
                }
            }
        }
    }

    private void UpdateGeometryFromOutputType(IMFMediaType outType)
    {
        try
        {
            var packed = outType.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            var w = (int)(packed >> 32);
            var h = (int)(packed & 0xFFFFFFFF);
            if (w > 0 && h > 0)
            {
                _surfaceWidth = w;
                _surfaceHeight = h;
            }
        }
        catch
        {
            _surfaceWidth = _expectedWidth;
            _surfaceHeight = _expectedHeight;
        }

        _defaultStride = _surfaceWidth;
        try
        {
            var s = (int)outType.GetUInt32(MediaTypeAttributeKeys.DefaultStride);
            if (s != 0) _defaultStride = Math.Abs(s);
        }
        catch
        {
        }

        _cropX = 0;
        _cropY = 0;
        _cropWidth = Math.Min(_expectedWidth, _surfaceWidth);
        _cropHeight = Math.Min(_expectedHeight, _surfaceHeight);

        try
        {
            var blob = outType.GetBlob(MediaTypeAttributeKeys.MinimumDisplayAperture);
            if (blob is { Length: >= 16 })
            {
                var offX = BitConverter.ToInt16(blob, 2);
                var offY = BitConverter.ToInt16(blob, 6);
                var areaW = BitConverter.ToInt32(blob, 8);
                var areaH = BitConverter.ToInt32(blob, 12);
                if (areaW > 0 && areaH > 0 && offX + areaW <= _surfaceWidth && offY + areaH <= _surfaceHeight)
                {
                    _cropX = Math.Max(0, (int)offX);
                    _cropY = Math.Max(0, (int)offY);
                    _cropWidth = areaW;
                    _cropHeight = areaH;
                }
            }
        }
        catch
        {
        }
    }

    private static unsafe void ConvertNv12ToBgra32(
        byte[] nv12,
        int yStride,
        int surfaceHeight,
        int cropX,
        int cropY,
        int width,
        int height,
        byte[] bgra)
    {
        var uvOffset = yStride * surfaceHeight;
        fixed (byte* pSrc = nv12)
        fixed (byte* pDst = bgra)
        {
            var pUvBase = pSrc + uvOffset;
            for (var y = 0; y < height; y++)
            {
                var sy = y + cropY;
                var yRow = pSrc + sy * yStride + cropX;
                var uvRow = pUvBase + (sy >> 1) * yStride;
                var dstRow = pDst + y * width * 4;

                for (var x = 0; x < width; x++)
                {
                    var sx = x + cropX;
                    var yVal = yRow[sx - cropX] - 16;
                    if (yVal < 0) yVal = 0;

                    var uvIdx = (sx & ~1);
                    var u = uvRow[uvIdx] - 128;
                    var v = uvRow[uvIdx + 1] - 128;

                    var c = 298 * yVal;
                    var r = (c + 409 * v + 128) >> 8;
                    var g = (c - 100 * u - 208 * v + 128) >> 8;
                    var b = (c + 516 * u + 128) >> 8;

                    var px = dstRow + (x << 2);
                    px[0] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
                    px[1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
                    px[2] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
                    px[3] = 255;
                }
            }
        }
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

    private unsafe int SetCodecApiUInt32(Guid api, uint value)
    {
        if (_codecApiPtr == IntPtr.Zero) return -1;
        var v = new VariantStruct { vt = 19, uintVal = value };
        try
        {
            var vtable = *(IntPtr**)_codecApiPtr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, VariantStruct*, int>)vtable[9];
            return fn(_codecApiPtr, &api, &v);
        }
        catch
        {
            return -1;
        }
    }

    private static ulong PackUInt32Pair(uint high, uint low) => ((ulong)high << 32) | low;

    private void ReleaseDecoderOnly()
    {
        if (_codecApiPtr != IntPtr.Zero)
        {
            Marshal.Release(_codecApiPtr);
            _codecApiPtr = IntPtr.Zero;
        }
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
            ReleaseDecoderOnly();
            if (_mfStarted)
            {
                try { MediaFactory.MFShutdown(); } catch { }
                _mfStarted = false;
            }
        }
    }
}

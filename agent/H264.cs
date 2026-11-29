using System.Runtime.InteropServices;

namespace Shellbridge;

/// <summary>
/// H.264 for the live view, by Windows' own software encoder (Media Foundation's H.264 Encoder MFT, part of every
/// Windows edition except N): Constrained Baseline (no B-frames, so every frame can be shown as it arrives), low
/// latency (one output per input), Annex B with SPS and PPS on every keyframe. Frames go in as top-down BGRA and
/// are converted to NV12 here (BT.709, limited range). All calls on one thread, with COM initialized on it.
/// </summary>
sealed unsafe partial class H264Encoder : IDisposable
{
    static readonly Guid CLSID_MSH264Encoder = new("6ca50344-051a-4ded-9779-a43305165e35");
    static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_NV12 = new("3231564e-0000-0010-8000-00aa00389b71");
    static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    static readonly Guid MF_MT_MPEG_SEQUENCE_HEADER = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    static readonly Guid MF_MT_YUV_MATRIX = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    static readonly Guid MF_MT_VIDEO_PRIMARIES = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    static readonly Guid MF_MT_TRANSFER_FUNCTION = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    static readonly Guid MFSampleExtension_CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");
    static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");

    const int NeedMoreInput = unchecked((int)0xC00D6D72); // MF_E_TRANSFORM_NEED_MORE_INPUT
    const int StreamChange = unchecked((int)0xC00D6D61); // MF_E_TRANSFORM_STREAM_CHANGE
    const int NotAccepting = unchecked((int)0xC00D36B5); // MF_E_NOTACCEPTING
    const uint ProvidesSamples = 0x100, CanProvideSamples = 0x200; // MFT_OUTPUT_STREAM_(CAN_)PROVIDE(S)_SAMPLES

    static readonly object StartGate = new();
    static bool started;

    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public int Bitrate { get; private set; }

    IntPtr transform, codecApi;
    bool encoderSamples;
    int outputSize;
    long frameIndex;
    byte[] nv12 = [];
    byte[]? sequenceHeader;

    [StructLayout(LayoutKind.Sequential)]
    struct OutputStreamInfo
    {
        public uint Flags, Size, Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct OutputDataBuffer
    {
        public uint StreamId;
        public IntPtr Sample;
        public uint Status;
        public IntPtr Events;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct Variant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint UInt;
    }

    H264Encoder(int width, int height, int fps, int bitrate)
    {
        (Width, Height, Fps, Bitrate) = (width, height, fps, bitrate);
    }

    /// <summary>An encoder for frames of this size (both even); throws, with the reason, when Windows has none.</summary>
    public static H264Encoder Create(int width, int height, int fps, int bitrate)
    {
        if (width < 64 || height < 64 || (width & 1) != 0 || (height & 1) != 0) throw new ArgumentException($"cannot encode {width}×{height}");
        var e = new H264Encoder(width, height, fps, bitrate);
        try
        {
            e.Open();
            return e;
        }
        catch
        {
            e.Dispose();
            throw;
        }
    }

    void Open()
    {
        lock (StartGate)
        {
            if (!started)
            {
                Com.Check(MFStartup(0x00020070 /* MF_VERSION */, 0), "MFStartup (Media Foundation)");
                started = true;
            }
        }
        var clsid = CLSID_MSH264Encoder;
        var iid = IID_IMFTransform;
        IntPtr t;
        Com.Check(Com.CoCreateInstance(&clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, &iid, &t), "the H.264 encoder");
        transform = t;

        IntPtr attributes;
        if (Call(transform, 8, &attributes) >= 0 && attributes != IntPtr.Zero) // GetAttributes
        {
            SetUInt32(attributes, MF_LOW_LATENCY, 1);
            Com.Release(ref attributes);
        }
        if (Com.QueryInterface(transform, IID_ICodecAPI, out var api) >= 0)
        {
            codecApi = api;
            SetCodecValue(CODECAPI_AVEncMPVGOPSize, (uint)(Fps * 60)); // a keyframe a minute; more when asked
        }

        // An encoder takes its output type first.
        var output = MediaType(MFVideoFormat_H264);
        try
        {
            SetUInt32(output, MF_MT_AVG_BITRATE, (uint)Bitrate);
            SetUInt32(output, MF_MT_MPEG2_PROFILE, 66); // eAVEncH264VProfile_Base: constrained baseline
            Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Com.Slot(transform, 16))(transform, 0, output, 0), "SetOutputType");
        }
        finally
        {
            Com.Release(ref output);
        }
        var input = MediaType(MFVideoFormat_NV12);
        try
        {
            Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Com.Slot(transform, 15))(transform, 0, input, 0), "SetInputType");
        }
        finally
        {
            Com.Release(ref input);
        }

        OutputStreamInfo info;
        Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, OutputStreamInfo*, int>)Com.Slot(transform, 7))(transform, 0, &info), "GetOutputStreamInfo");
        encoderSamples = (info.Flags & (ProvidesSamples | CanProvideSamples)) == ProvidesSamples;
        outputSize = Math.Max((int)info.Size, Width * Height * 3 / 2);
        Message(0x10000000); // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
        Message(0x10000003); // MFT_MESSAGE_NOTIFY_START_OF_STREAM
    }

    IntPtr MediaType(Guid subtype)
    {
        IntPtr t;
        Com.Check(MFCreateMediaType(&t), "MFCreateMediaType");
        SetGuid(t, MF_MT_MAJOR_TYPE, MFMediaType_Video);
        SetGuid(t, MF_MT_SUBTYPE, subtype);
        SetUInt64(t, MF_MT_FRAME_SIZE, ((ulong)Width << 32) | (uint)Height);
        SetUInt64(t, MF_MT_FRAME_RATE, ((ulong)Fps << 32) | 1);
        SetUInt64(t, MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1);
        SetUInt32(t, MF_MT_INTERLACE_MODE, 2); // progressive
        SetUInt32(t, MF_MT_YUV_MATRIX, 1); // BT.709
        SetUInt32(t, MF_MT_VIDEO_NOMINAL_RANGE, 2); // 16-235
        SetUInt32(t, MF_MT_VIDEO_PRIMARIES, 2); // BT.709
        SetUInt32(t, MF_MT_TRANSFER_FUNCTION, 5); // BT.709
        return t;
    }

    /// <summary>Changes the bitrate as it runs (Auto); false when this encoder cannot (make a new one).</summary>
    public bool SetBitrate(int bitrate)
    {
        if (codecApi == IntPtr.Zero || !SetCodecValue(CODECAPI_AVEncCommonMeanBitRate, (uint)bitrate)) return false;
        Bitrate = bitrate;
        return true;
    }

    /// <summary>Asks for the next frame to be a keyframe; false when this encoder cannot be asked (make a new one).</summary>
    public bool ForceKeyFrame() => codecApi != IntPtr.Zero && SetCodecValue(CODECAPI_AVEncVideoForceKeyFrame, 1);

    /// <summary>
    /// Encodes one top-down BGRA frame (rows <paramref name="stride"/> bytes apart; its top-left Width × Height
    /// pixels). Null when the encoder gave nothing back for it.
    /// </summary>
    public byte[]? Encode(byte[] bgra, int stride, out bool keyFrame)
    {
        ToNv12(bgra, stride);
        IntPtr buffer = IntPtr.Zero, sample = IntPtr.Zero;
        try
        {
            Com.Check(MFCreateMemoryBuffer((uint)nv12.Length, &buffer), "MFCreateMemoryBuffer");
            byte* data;
            uint max, current;
            Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Com.Slot(buffer, 3))(buffer, &data, &max, &current), "Lock");
            nv12.AsSpan().CopyTo(new Span<byte>(data, nv12.Length));
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Com.Slot(buffer, 4))(buffer); // Unlock
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Com.Slot(buffer, 6))(buffer, (uint)nv12.Length); // SetCurrentLength
            Com.Check(MFCreateSample(&sample), "MFCreateSample");
            Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Com.Slot(sample, 42))(sample, buffer), "AddBuffer");
            var duration = 10_000_000L / Fps;
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Com.Slot(sample, 36))(sample, frameIndex * duration); // SetSampleTime
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Com.Slot(sample, 38))(sample, duration); // SetSampleDuration
            frameIndex++;

            var parts = new List<byte[]>();
            var key = false;
            var hr = ProcessInput(sample);
            if (hr == NotAccepting)
            {
                Drain(parts, ref key);
                hr = ProcessInput(sample);
            }
            Com.Check(hr, "ProcessInput");
            Drain(parts, ref key);
            keyFrame = key;
            if (parts.Count == 0) return null;
            var all = parts.Count == 1 ? parts[0] : parts.SelectMany(p => p).ToArray();
            if (key && !HasSps(all))
            {
                sequenceHeader ??= SequenceHeader();
                if (sequenceHeader is not null) all = [.. sequenceHeader, .. all];
            }
            return all;
        }
        finally
        {
            Com.Release(ref sample);
            Com.Release(ref buffer);
        }
    }

    int ProcessInput(IntPtr sample) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Com.Slot(transform, 24))(transform, 0, sample, 0);

    /// <summary>Takes every output the encoder has ready.</summary>
    void Drain(List<byte[]> parts, ref bool key)
    {
        for (var round = 0; round < 16; round++)
        {
            IntPtr mine = IntPtr.Zero;
            if (!encoderSamples)
            {
                IntPtr buffer;
                Com.Check(MFCreateSample(&mine), "MFCreateSample");
                Com.Check(MFCreateMemoryBuffer((uint)outputSize, &buffer), "MFCreateMemoryBuffer");
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Com.Slot(mine, 42))(mine, buffer);
                Com.Release(ref buffer);
            }
            var db = new OutputDataBuffer { Sample = mine };
            uint status;
            var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, OutputDataBuffer*, uint*, int>)Com.Slot(transform, 25))(transform, 0, 1, &db, &status);
            if (db.Events != IntPtr.Zero) Com.Release(ref db.Events);
            var produced = db.Sample;
            try
            {
                if (hr == NeedMoreInput) return;
                if (hr == StreamChange)
                {
                    // The encoder changed its output type (usually before its first frame): take the one it offers.
                    IntPtr type;
                    Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, int>)Com.Slot(transform, 14))(transform, 0, 0, &type), "GetOutputAvailableType");
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Com.Slot(transform, 16))(transform, 0, type, 0);
                    Com.Release(ref type);
                    Com.Check(hr, "SetOutputType");
                    sequenceHeader = null;
                    continue;
                }
                Com.Check(hr, "ProcessOutput");
                if (produced == IntPtr.Zero) continue;
                uint clean;
                var cleanPoint = MFSampleExtension_CleanPoint;
                if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)Com.Slot(produced, 7))(produced, &cleanPoint, &clean) >= 0 && clean != 0) key = true; // GetUINT32
                IntPtr contiguous;
                Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Com.Slot(produced, 41))(produced, &contiguous), "ConvertToContiguousBuffer");
                try
                {
                    byte* data;
                    uint max, length;
                    Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Com.Slot(contiguous, 3))(contiguous, &data, &max, &length), "Lock");
                    if (length > 0) parts.Add(new ReadOnlySpan<byte>(data, (int)length).ToArray());
                    ((delegate* unmanaged[Stdcall]<IntPtr, int>)Com.Slot(contiguous, 4))(contiguous);
                }
                finally
                {
                    Com.Release(ref contiguous);
                }
            }
            finally
            {
                if (produced != IntPtr.Zero && produced != mine) Com.Release(ref produced);
                Com.Release(ref mine);
            }
        }
    }

    /// <summary>The SPS and PPS from the output type, for keyframes that come without them.</summary>
    byte[]? SequenceHeader()
    {
        IntPtr type;
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Com.Slot(transform, 18))(transform, 0, &type) < 0) return null; // GetOutputCurrentType
        try
        {
            uint size;
            var key = MF_MT_MPEG_SEQUENCE_HEADER;
            if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)Com.Slot(type, 14))(type, &key, &size) < 0 || size == 0) return null; // GetBlobSize
            var blob = new byte[size];
            fixed (byte* b = blob)
            {
                if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, byte*, uint, uint*, int>)Com.Slot(type, 15))(type, &key, b, size, &size) < 0) return null; // GetBlob
            }
            return HasSps(blob) ? blob : null;
        }
        finally
        {
            Com.Release(ref type);
        }
    }

    /// <summary>Whether this Annex B data has a sequence parameter set (NAL unit type 7).</summary>
    static bool HasSps(byte[] data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 && (data[i + 3] & 0x1F) == 7) return true;
        }
        return false;
    }

    /// <summary>BGRA to NV12 (BT.709, limited range): Y per pixel, U and V per 2×2 block, from the block's average colour.</summary>
    void ToNv12(byte[] bgra, int stride)
    {
        int w = Width, h = Height, lumaSize = w * h;
        if (nv12.Length != lumaSize * 3 / 2) nv12 = new byte[lumaSize * 3 / 2];
        if (bgra.Length < (h - 1) * stride + w * 4) throw new ArgumentException("the frame is smaller than the encoder's");
        fixed (byte* src = bgra, dst = nv12)
        {
            for (var y = 0; y < h; y += 2)
            {
                byte* a = src + y * stride, b = a + stride;
                byte* ya = dst + y * w, yb = ya + w, uv = dst + lumaSize + y / 2 * w;
                for (var x = 0; x < w; x += 2, a += 8, b += 8)
                {
                    int b0 = a[0], g0 = a[1], r0 = a[2], b1 = a[4], g1 = a[5], r1 = a[6];
                    int b2 = b[0], g2 = b[1], r2 = b[2], b3 = b[4], g3 = b[5], r3 = b[6];
                    ya[x] = Luma(r0, g0, b0);
                    ya[x + 1] = Luma(r1, g1, b1);
                    yb[x] = Luma(r2, g2, b2);
                    yb[x + 1] = Luma(r3, g3, b3);
                    int r = (r0 + r1 + r2 + r3 + 2) >> 2, g = (g0 + g1 + g2 + g3 + 2) >> 2, bl = (b0 + b1 + b2 + b3 + 2) >> 2;
                    uv[x] = (byte)(((-26 * r - 87 * g + 112 * bl + 128) >> 8) + 128);
                    uv[x + 1] = (byte)(((112 * r - 102 * g - 10 * bl + 128) >> 8) + 128);
                }
            }
        }
    }

    static byte Luma(int r, int g, int b) => (byte)(((47 * r + 157 * g + 16 * b + 128) >> 8) + 16);

    void Message(uint message) => ((delegate* unmanaged[Stdcall]<IntPtr, uint, nuint, int>)Com.Slot(transform, 23))(transform, message, 0);

    bool SetCodecValue(Guid api, uint value)
    {
        var v = new Variant { Type = 19 /* VT_UI4 */, UInt = value };
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)Com.Slot(codecApi, 9))(codecApi, &api, &v) >= 0; // SetValue
    }

    static int Call(IntPtr obj, int slot, IntPtr* result) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Com.Slot(obj, slot))(obj, result);

    static void SetUInt32(IntPtr attributes, Guid key, uint value) =>
        Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)Com.Slot(attributes, 21))(attributes, &key, value), "SetUINT32");

    static void SetUInt64(IntPtr attributes, Guid key, ulong value) =>
        Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong, int>)Com.Slot(attributes, 22))(attributes, &key, value), "SetUINT64");

    static void SetGuid(IntPtr attributes, Guid key, Guid value) =>
        Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Com.Slot(attributes, 24))(attributes, &key, &value), "SetGUID");

    public void Dispose()
    {
        Com.Release(ref codecApi);
        Com.Release(ref transform);
    }

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMediaType(IntPtr* type);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateSample(IntPtr* sample);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMemoryBuffer(uint maxLength, IntPtr* buffer);
}

using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

// This process has no audio input device. It accepts bounded PCM blocks over its
// private standard streams and owns all native inference resources until exit.
internal static class StreamingWorker
{
    internal const int Signature = 0x52435631;
    internal const int FrameBytes = 5120; // 160 ms, 16 kHz, signed mono PCM
    internal const int Begin = -1, Discard = -2, End = 0;
    private const string Library = "sherpa-onnx-c-api.dll";

    // Layout of the pinned x64 C ABI. No native header or SDK is required to build the app.
    [StructLayout(LayoutKind.Sequential)]
    private struct OnlineModel
    {
        public IntPtr encoder, decoder, joiner, paraformerEncoder, paraformerDecoder, ctc, tokens;
        public int threads;
        public IntPtr provider;
        public int debug;
        public IntPtr modelType, modelingUnit, bpe, tokenBuffer;
        public int tokenLength;
        public IntPtr nemo, tone, kaldi;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct OnlineConfig
    {
        public int sampleRate, features;
        public OnlineModel model;
        public IntPtr method;
        public int paths, useEndpoint;
        public float blankTimeout, speechTimeout, maxDuration;
        public IntPtr hotwordFile;
        public float score;
        public IntPtr graph;
        public int active;
        public IntPtr rules, archives;
        public float penalty;
        public IntPtr hotwords;
        public int hotwordsLength;
        public IntPtr directory, lexicon, replacements;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxCreateOnlineRecognizer(ref OnlineConfig config);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOnlineRecognizer(IntPtr recognizer);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxCreateOnlineStream(IntPtr recognizer);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOnlineStream(IntPtr stream);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxOnlineStreamAcceptWaveform(IntPtr stream, int rate, float[] samples, int length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SherpaOnnxIsOnlineStreamReady(IntPtr recognizer, IntPtr stream);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SherpaOnnxOnlineStreamIsEndpoint(IntPtr recognizer, IntPtr stream);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDecodeOnlineStream(IntPtr recognizer, IntPtr stream);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxGetOnlineStreamResult(IntPtr recognizer, IntPtr stream);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOnlineRecognizerResult(IntPtr result);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxOnlineStreamInputFinished(IntPtr stream);

    private static IntPtr Load(string root)
    {
        if (IntPtr.Size != 8 || Marshal.SizeOf<OnlineModel>() != 144 || Marshal.SizeOf<OnlineConfig>() != 280)
            throw new InvalidOperationException();
        // Restrict dependency lookup to the verified directory and System32.
        foreach (string file in new[] { "onnxruntime.dll", Library })
            if (LoadLibraryExW(Path.Combine(root, file), IntPtr.Zero, 0x900) == IntPtr.Zero)
                throw new InvalidOperationException();
        var pointers = new System.Collections.Generic.List<IntPtr>();
        IntPtr Str(string name)
        {
            byte[] value = Encoding.UTF8.GetBytes(name + '\0');
            var ptr = Marshal.AllocHGlobal(value.Length);
            pointers.Add(ptr);
            Marshal.Copy(value, 0, ptr, value.Length);
            return ptr;
        }
        try
        {
            var config = new OnlineConfig
            {
                sampleRate = 16000,
                features = 80,
                model = new OnlineModel
                {
                    encoder = Str(Path.Combine(root, "encoder.int8.onnx")),
                    decoder = Str(Path.Combine(root, "decoder.onnx")),
                    joiner = Str(Path.Combine(root, "joiner.int8.onnx")),
                    tokens = Str(Path.Combine(root, "tokens.txt")),
                    threads = 1,
                    provider = Str("cpu")
                },
                method = Str("greedy_search"),
                // A short pause often separates a command from a correction or a negation.
                // Hold-to-talk and the close button finish immediately, independently of this timeout.
                useEndpoint = 1,
                blankTimeout = 5.0f,
                speechTimeout = 2.8f,
                maxDuration = 120
            };
            IntPtr engine = SherpaOnnxCreateOnlineRecognizer(ref config);
            if (engine == IntPtr.Zero)
                throw new InvalidOperationException();
            return engine;
        }
        finally { foreach (var ptr in pointers) Marshal.FreeHGlobal(ptr); }
    }

    private static string Result(IntPtr engine, IntPtr stream)
    {
        var result = SherpaOnnxGetOnlineStreamResult(engine, stream);
        if (result == IntPtr.Zero)
            throw new InvalidDataException();
        try
        {
            IntPtr ptr = Marshal.ReadIntPtr(result);
            if (ptr == IntPtr.Zero)
                return "";
            int n = 0;
            while (n < 32768 && Marshal.ReadByte(ptr, n) != 0)
                n++;
            if (n == 32768)
                throw new InvalidDataException();
            byte[] bytes = new byte[n];
            Marshal.Copy(ptr, bytes, 0, n);
            return Encoding.UTF8.GetString(bytes).Trim();
        }
        finally { SherpaOnnxDestroyOnlineRecognizerResult(result); }
    }

    internal static int Run(string root)
    {
        try
        {
            using (var input = new BinaryReader(Console.OpenStandardInput()))
            using (var output = new BinaryWriter(Console.OpenStandardOutput()))
            {
                if (input.ReadInt32() != Signature)
                    return 2;
                using (VoicePack.Verify(root))
                {
                    var engine = Load(root);
                    IntPtr stream = IntPtr.Zero;
                    int total = 0;
                    var samples = new float[FrameBytes / 2];
                    try
                    {
                        output.Write(Signature);
                        output.Flush();
                        while (true)
                        {
                            int n = input.ReadInt32();
                            if (n == Begin || n == Discard)
                            {
                                if (stream != IntPtr.Zero)
                                    SherpaOnnxDestroyOnlineStream(stream);
                                stream = IntPtr.Zero;
                                if (n == Begin)
                                {
                                    stream = SherpaOnnxCreateOnlineStream(engine);
                                    if (stream == IntPtr.Zero)
                                        return 3;
                                }
                                total = 0;
                                continue;
                            }
                            if (stream == IntPtr.Zero || n < 0 || n > FrameBytes || (n & 1) != 0 ||
                                (total += n) > 125 * 32000)
                                return 2;
                            if (n == End)
                                SherpaOnnxOnlineStreamInputFinished(stream);
                            else
                            {
                                byte[] bytes = input.ReadBytes(n);
                                if (bytes.Length != n)
                                    return 2;
                                for (int j = 0; j < n; j += 2)
                                    samples[j / 2] = (short)(bytes[j] | (bytes[j + 1] << 8)) / 32768f;
                                SherpaOnnxOnlineStreamAcceptWaveform(stream, 16000, samples, n / 2);
                            }
                            while (SherpaOnnxIsOnlineStreamReady(engine, stream) == 1)
                                SherpaOnnxDecodeOnlineStream(engine, stream);
                            output.Write(SherpaOnnxOnlineStreamIsEndpoint(engine, stream) == 1);
                            output.Write(Result(engine, stream));
                            output.Flush();
                            if (n == End)
                            {
                                SherpaOnnxDestroyOnlineStream(stream);
                                stream = IntPtr.Zero;
                            }
                        }
                    }
                    finally
                    {
                        if (stream != IntPtr.Zero)
                            SherpaOnnxDestroyOnlineStream(stream);
                        SherpaOnnxDestroyOnlineRecognizer(engine);
                    }
                }
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception) { return 3; }
    }
}

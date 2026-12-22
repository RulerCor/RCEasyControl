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
    internal const int Begin = -1, Discard = -2, BeginContinuous = -3, End = 0;
    private const int SampleRate = 16000;
    private const int MaxSingleBytes = 125 * SampleRate * 2;
    private const int NativeMaxSeconds = 120;
    private const int MaxContinuousSamples = 150 * SampleRate;
    private const int SilenceSamples = 17600; // 1.1 seconds of exact PCM silence.
    private const int PreRollSamples = 6 * FrameBytes / 2; // 960 ms, shorter than either endpoint pause.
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

    [StructLayout(LayoutKind.Sequential)]
    private struct OnlineResult
    {
        public IntPtr text, tokens, tokenArray, timestamps;
        public int count;
        public IntPtr json;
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

    private static IntPtr Load(string root, int inferenceThreads)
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
                sampleRate = SampleRate,
                features = 80,
                model = new OnlineModel
                {
                    encoder = Str(Path.Combine(root, "encoder.int8.onnx")),
                    decoder = Str(Path.Combine(root, "decoder.onnx")),
                    joiner = Str(Path.Combine(root, "joiner.int8.onnx")),
                    tokens = Str(Path.Combine(root, "tokens.txt")),
                    // Verified model metadata is fixed by the pack manifest. Supplying
                    // the exact type avoids a second model load for format discovery.
                    modelType = Str("zipformer2"),
                    threads = inferenceThreads,
                    provider = Str("cpu")
                },
                method = Str("greedy_search"),
                // A short pause often separates a command from a correction or a negation.
                // Hold-to-talk and the close button finish immediately, independently of this timeout.
                useEndpoint = 1,
                blankTimeout = 5.0f,
                speechTimeout = 2.8f,
                maxDuration = NativeMaxSeconds
            };
            IntPtr engine = SherpaOnnxCreateOnlineRecognizer(ref config);
            if (engine == IntPtr.Zero)
                throw new InvalidOperationException();
            return engine;
        }
        finally { foreach (var ptr in pointers) Marshal.FreeHGlobal(ptr); }
    }

    private static (string Text, float LastTokenSeconds) Result(IntPtr engine, IntPtr stream, bool readTiming = false)
    {
        var result = SherpaOnnxGetOnlineStreamResult(engine, stream);
        if (result == IntPtr.Zero)
            throw new InvalidDataException();
        try
        {
            IntPtr ptr = Marshal.ReadIntPtr(result);
            if (ptr == IntPtr.Zero)
                return ("", float.NaN);
            int n = 0;
            while (n < 32768 && Marshal.ReadByte(ptr, n) != 0)
                n++;
            if (n == 32768)
                throw new InvalidDataException();
            byte[] bytes = new byte[n];
            Marshal.Copy(ptr, bytes, 0, n);
            float lastToken = float.NaN;
            if (readTiming)
            {
                var native = Marshal.PtrToStructure<OnlineResult>(result);
                if (native.timestamps != IntPtr.Zero && native.count > 0 && native.count <= 32768)
                {
                    var timestamp = new float[1];
                    Marshal.Copy(IntPtr.Add(native.timestamps, (native.count - 1) * sizeof(float)), timestamp, 0, 1);
                    lastToken = timestamp[0];
                }
            }
            return (Encoding.UTF8.GetString(bytes).Trim(), lastToken);
        }
        finally { SherpaOnnxDestroyOnlineRecognizerResult(result); }
    }

    private sealed class DecodingSession : IDisposable
    {
        private readonly IntPtr engine;
        private readonly float[] block = new float[FrameBytes / 2];
        private readonly float[] preRoll = new float[PreRollSamples];
        private IntPtr stream;
        private int streamSamples, zeroSamples, preRollCount;
        private bool active, continuous, hypotheses;

        internal DecodingSession(IntPtr engine) => this.engine = engine;

        internal void Begin(bool active, bool continuous, bool hypotheses)
        {
            CloseStream();
            preRollCount = 0;
            this.active = active;
            this.continuous = continuous;
            this.hypotheses = hypotheses;
            if (active && !continuous)
                OpenStream();
        }

        internal bool Accepts(int bytes) =>
            active && bytes >= 0 && bytes <= FrameBytes && (bytes & 1) == 0 &&
            (continuous || streamSamples * 2 + bytes <= MaxSingleBytes);

        internal (bool Endpoint, string Text) Push(byte[] bytes)
        {
            int count = bytes.Length / 2;
            if (count == 0)
            {
                active = false;
                if (stream == IntPtr.Zero)
                    return (false, "");
                Finish();
                bool endpoint = SherpaOnnxOnlineStreamIsEndpoint(engine, stream) == 1;
                string text = Result(engine, stream).Text;
                CloseStream();
                return (endpoint, text);
            }

            int lastNonzero = -1;
            for (int i = 0; i < count; i++)
            {
                int sample = (short)(bytes[2 * i] | (bytes[2 * i + 1] << 8));
                block[i] = sample / 32768f;
                if (sample != 0)
                    lastNonzero = i;
            }
            if (!continuous)
            {
                Feed(block, count);
                Decode();
                return (SherpaOnnxOnlineStreamIsEndpoint(engine, stream) == 1, Result(engine, stream).Text);
            }

            // Sleep only on digital silence. Even one nonzero sample wakes the decoder, and
            // blocks below any amplitude threshold still get decoded at their original gain.
            if (stream == IntPtr.Zero && lastNonzero >= 0)
            {
                OpenStream();
                if (preRollCount != 0)
                    Feed(preRoll, preRollCount);
            }
            Remember(count);
            if (stream == IntPtr.Zero)
                return (false, "");

            zeroSamples = lastNonzero < 0 ? zeroSamples + count : count - lastNonzero - 1;
            Feed(block, count);
            if (zeroSamples >= SilenceSamples || streamSamples >= MaxContinuousSamples)
            {
                // A natural pause permits a flush and a clean stream. Only the hard resource
                // limit can force a boundary in ongoing audio, and its speech must not be replayed.
                if (zeroSamples < SilenceSamples)
                    preRollCount = 0;
                Finish();
                string text = Result(engine, stream).Text;
                CloseStream();
                return (true, text);
            }

            Decode();
            bool nativeEndpoint = SherpaOnnxOnlineStreamIsEndpoint(engine, stream) == 1;
            bool durationMayBeEndpoint = nativeEndpoint && streamSamples >= NativeMaxSeconds * SampleRate;
            var result = nativeEndpoint || hypotheses ? Result(engine, stream, durationMayBeEndpoint) : ("", float.NaN);
            // The native 120 s rule alone is not a speech boundary. For a long utterance,
            // require a trailing token-free pause with room for the encoder's lookahead.
            bool safeEndpoint = nativeEndpoint && (!durationMayBeEndpoint ||
                result.Item2 >= 0 && streamSamples / (float)SampleRate - result.Item2 >= 3.2f);
            if (safeEndpoint)
                CloseStream();
            return (safeEndpoint, safeEndpoint || hypotheses ? result.Item1 : "");
        }

        private void Remember(int count)
        {
            int keep = Math.Min(preRollCount, preRoll.Length - count);
            Array.Copy(preRoll, preRollCount - keep, preRoll, 0, keep);
            Array.Copy(block, 0, preRoll, keep, count);
            preRollCount = keep + count;
        }

        private void OpenStream()
        {
            stream = SherpaOnnxCreateOnlineStream(engine);
            if (stream == IntPtr.Zero)
                throw new InvalidOperationException();
        }

        private void Feed(float[] samples, int count)
        {
            SherpaOnnxOnlineStreamAcceptWaveform(stream, SampleRate, samples, count);
            streamSamples += count;
        }

        private void Decode()
        {
            while (SherpaOnnxIsOnlineStreamReady(engine, stream) == 1)
                SherpaOnnxDecodeOnlineStream(engine, stream);
        }

        private void Finish()
        {
            SherpaOnnxOnlineStreamInputFinished(stream);
            Decode();
        }

        private void CloseStream()
        {
            if (stream != IntPtr.Zero)
                SherpaOnnxDestroyOnlineStream(stream);
            stream = IntPtr.Zero;
            streamSamples = zeroSamples = 0;
        }

        public void Dispose() => CloseStream();
    }

    internal static int Run(string root) => Run(root, 1);

    internal static int Run(string root, int inferenceThreads)
    {
        if (inferenceThreads < 1 || inferenceThreads > 3)
            return 2;
        try
        {
            using (var input = new BinaryReader(Console.OpenStandardInput()))
            using (var output = new BinaryWriter(Console.OpenStandardOutput()))
            {
                if (input.ReadInt32() != Signature)
                    return 2;
                using (VoicePack.Verify(root))
                {
                    var engine = Load(root, inferenceThreads);
                    bool allowHypotheses = Environment.GetEnvironmentVariable(StreamingVoice.HypothesesProtocol) == "1";
                    try
                    {
                        using var session = new DecodingSession(engine);
                        output.Write(allowHypotheses ? StreamingVoice.HypothesesSignature : Signature);
                        output.Flush();
                        while (true)
                        {
                            int n = input.ReadInt32();
                            bool beginWithHypotheses = allowHypotheses && n == StreamingVoice.BeginContinuousWithHypotheses;
                            if (n == Begin || n == BeginContinuous || n == Discard || beginWithHypotheses)
                            {
                                session.Begin(n != Discard, n == BeginContinuous || beginWithHypotheses, beginWithHypotheses);
                                continue;
                            }
                            if (!session.Accepts(n))
                                return 2;
                            byte[] bytes = input.ReadBytes(n);
                            if (bytes.Length != n)
                                return 2;
                            var reply = session.Push(bytes);
                            output.Write(reply.Endpoint);
                            output.Write(reply.Text);
                            output.Flush();
                        }
                    }
                    finally
                    {
                        SherpaOnnxDestroyOnlineRecognizer(engine);
                    }
                }
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception) { return 3; }
    }
}

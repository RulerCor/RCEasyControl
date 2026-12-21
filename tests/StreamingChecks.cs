using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Linq;
using System.Collections.Generic;

internal static class StreamingChecks
{
    const string TestPath = "RCEASYCONTROL_TEST_STREAM_ROOT";

    // Source is synthesized or an explicitly provided file. Never opens the microphone.
    internal sealed class PacedInput : PilotVoice.HoldAudioInput
    {
        readonly byte[] source;
        public readonly Stopwatch Clock = new Stopwatch();
        public readonly ManualResetEventSlim Started = new ManualResetEventSlim();
        readonly bool paced, hold;
        readonly object gate = new object();
        bool sealedInput, aborted;
        int limit;
        internal PacedInput(byte[] pcm, bool realTime, bool holdToTalk)
        {
            source = pcm;
            paced = realTime;
            hold = holdToTalk;
            limit = source.Length;
        }
        internal override void Start()
        {
            Clock.Start();
            Started.Set();
        }
        internal override void Finish()
        {
            lock (gate)
            {
                if (sealedInput)
                    return;
                sealedInput = true;
                if (paced)
                    limit = (int)Math.Min(source.Length, Clock.ElapsedMilliseconds * 32);
                Monitor.PulseAll(gate);
            }
        }
        internal override void Abort()
        {
            lock (gate)
            {
                aborted = true;
                Monitor.PulseAll(gate);
            }
        }
        protected override int ReadAudio(byte[] buffer, int offset, int count)
        {
            lock (gate)
            {
                int index = (int)Position;
                while (!aborted && !sealedInput && ((hold && index + count > limit) ||
                    paced && Clock.ElapsedMilliseconds * 32 < index + count))
                    Monitor.Wait(gate, 12);
                if (aborted)
                    return 0;
                int stop = limit + TrailingSilenceBytes;
                if (index >= stop)
                    return 0;
                int take = Math.Min(count, stop - index);
                int sound = Math.Min(take, Math.Max(0, limit - index));
                if (sound > 0)
                    Buffer.BlockCopy(source, index, buffer, offset, sound);
                Array.Clear(buffer, offset + sound, take - sound);
                MarkPadding(take - sound);
                return take;
            }
        }
    }

    static async Task<string> Check(byte[] pcm, bool paced, bool hold, bool cancel = false, bool cold = false)
    {
        var signal = new PacedInput(pcm, paced, hold);
        using (var voice = new PilotVoice(lang => new StreamingVoice(() => signal), TimeSpan.FromSeconds(38)))
        using (var stop = new CancellationTokenSource())
        {
            voice.Meter = new PilotVoice.InputMeter();
            long first = -1;
            var run = voice.ListenAsync("pack", stop.Token, hold, text =>
            {
                if (text.Length != 0)
                    Interlocked.CompareExchange(ref first, signal.Clock.ElapsedMilliseconds, -1);
            }, null);
            if (!signal.Started.Wait(5000))
                throw new Exception("Input did not start.");
            if (cancel)
            {
                await Task.Delay(100);
                stop.Cancel();
                try
                {
                    await run;
                    throw new Exception("Cancelled session returned audio.");
                }
                catch (OperationCanceledException) { return ""; }
            }
            if (paced)
                await Task.Delay(pcm.Length / 32 + 60);
            long released = signal.Clock.ElapsedMilliseconds;
            if (hold)
                voice.Finish();
            if (await Task.WhenAny(run, Task.Delay(32000)) != run)
                throw new TimeoutException();
            string final = await run;
            long end = signal.Clock.ElapsedMilliseconds;
            var level = voice.Meter.TakePeak();
            if ((level > 0) != pcm.Any(b => b != 0))
                throw new Exception("PCM level and fixture do not match.");
            if (paced && !cold && first < 0)
                throw new Exception("Missing preview.");
            Console.WriteLine("PCM {0} ms, preview {1} ms, finish {2} ms, total {3} ms | {4}",
                pcm.Length / 32, first, end - released, end, final);
            return final;
        }
    }

    static void CheckTail()
    {
        var tail = new StreamingVoice.ReleaseTail();
        var block = new byte[5120];
        for (int i = 0; i != 9; i++)
            if (tail.Keep(block, block.Length, 0) != block.Length)
                throw new Exception("Trimmed device audio.");
        if (tail.Keep(block, block.Length, 5120) != 0)
            throw new Exception("Duplicated a one-second pause.");
        block[5118] = 33;
        if (tail.Keep(block, 5120, 0) != 5120)
            throw new Exception("Dropped a final phoneme.");
        block[5118] = 0;
        int sent = 0;
        for (int i = 0; i != 7; i++)
            sent += tail.Keep(block, 5120, 5120);
        if (sent != 32000)
            throw new Exception("Missing context after a late sound.");
        block[1] = 255;
        if (tail.Keep(block, 5120, 4800) != 5120)
            throw new Exception("Clipped negative PCM.");
        block[1] = 0;
        sent = 5120;
        for (int i = 0; i != 7; i++)
            sent += tail.Keep(block, 5120, 5120);
        if (sent != 32002)
            throw new Exception("Wrong number of samples after a partial buffer.");
        Console.WriteLine("PASS retained device PCM and bounded generated tail");
    }

    static async Task Exercise()
    {
        CheckTail();
        var phrase = VoiceChecks.SynthesizePcm("zh-CN", "在目的地输入上海，然后点击查询");
        if (phrase == null)
        {
            Console.WriteLine("SKIP No Chinese synthesis voice.");
            return;
        }
        string text = await Check(phrase, true, true, cold: true);
        string script;
        if (!Spoken.TryConvert(text, out script) || !script.Contains("上海") || !script.Contains("查询"))
            throw new Exception("Held speech did not produce an editable task.");
        text = await Check(phrase, true, true);
        if (!Spoken.TryConvert(text, out script) || !script.Contains("点击 查询"))
            throw new Exception("Warm speech failed.");
        await Check(phrase, true, true, true);
        text = await Check(VoiceChecks.SynthesizePcm("zh-CN", "不要点击查询"), false, false);
        if (Spoken.TryConvert(text, out script))
            throw new Exception("Accepted a negative instruction.");
        text = await Check(new byte[32000], false, false);
        if (!string.IsNullOrWhiteSpace(text))
            throw new Exception("Silence produced a command.");
        Console.WriteLine("PASS cold and warm speech, cancellation, negative response, and silence");
    }

    public static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--streaming-worker")
            return StreamingWorker.Run(Environment.GetEnvironmentVariable(TestPath));
        if (args.Length == 0)
        {
            Console.WriteLine("SKIP Pass an extracted voice pack to test streaming.");
            return 0;
        }
        try
        {
            Environment.SetEnvironmentVariable(TestPath, Path.GetFullPath(args[0]));
            Exercise().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { StreamingVoice.Release(); }
    }
}

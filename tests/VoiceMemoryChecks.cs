using System;
using System.Diagnostics;
using System.Threading;

internal static class VoiceMemoryChecks
{
    private const ulong MiB = 1024 * 1024;

    private static int Main()
    {
        try
        {
            Require(VoiceMemory.Pressure(4096 * MiB, 8192 * MiB, 40) == VoiceMemoryPressure.Normal,
                "A machine with spare memory should use normal standby.");
            Require(VoiceMemory.Pressure(2047 * MiB, 8192 * MiB, 40) == VoiceMemoryPressure.Constrained &&
                VoiceMemory.Pressure(4096 * MiB, 1023 * MiB, 40) == VoiceMemoryPressure.Constrained &&
                VoiceMemory.Pressure(4096 * MiB, 8192 * MiB, 90) == VoiceMemoryPressure.Constrained,
                "Physical memory, commit, and system load should independently shorten standby.");
            Require(VoiceMemory.Pressure(511 * MiB, 8192 * MiB, 40) == VoiceMemoryPressure.Critical &&
                VoiceMemory.Pressure(4096 * MiB, 511 * MiB, 40) == VoiceMemoryPressure.Critical,
                "Critical physical or commit pressure should disable idle retention.");

            long second = Stopwatch.Frequency;
            Require(!VoiceMemory.Frequent(0, 121 * second, 121 * second) &&
                VoiceMemory.Frequent(second, 121 * second, 121 * second) &&
                !VoiceMemory.Frequent(second, 122 * second, 122 * second) &&
                !VoiceMemory.Frequent(second, 2 * second, 123 * second),
                "Frequent use requires two nearby captures that are still recent at the start of idle time.");

            int ordinary = VoiceMemory.IdleSeconds(true, false, false, VoiceMemoryPressure.Normal);
            int frequent = VoiceMemory.IdleSeconds(true, false, true, VoiceMemoryPressure.Normal);
            int constrained = VoiceMemory.IdleSeconds(true, false, true, VoiceMemoryPressure.Constrained);
            Require(frequent > ordinary && ordinary > constrained && constrained > 0,
                "Frequent use should extend the deadline only while spare memory permits it.");
            foreach (VoiceMemoryPressure pressure in Enum.GetValues(typeof(VoiceMemoryPressure)))
            {
                Require(VoiceMemory.IdleSeconds(false, false, true, pressure) == 0,
                    "A hidden idle engine should release at every pressure level.");
                Require(VoiceMemory.IdleSeconds(false, true, false, pressure) == Timeout.Infinite &&
                    VoiceMemory.IdleSeconds(true, true, true, pressure) == Timeout.Infinite,
                    "Idle pressure must never expire an active continuous conversation.");
            }
            Require(VoiceMemory.IdleSeconds(true, false, true, VoiceMemoryPressure.Critical) == 0,
                "Critical pressure must take precedence over recorded use frequency.");
            Console.WriteLine("PASS physical and commit pressure, usage frequency, foreground deadlines, active conversation protection");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

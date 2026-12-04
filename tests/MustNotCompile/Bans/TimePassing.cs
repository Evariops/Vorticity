using System;
using System.Threading;
using System.Threading.Tasks;

namespace MustNotCompile;

/// <summary>The ways of letting time pass that the library bans, each overload used once: a pause without a clock, a spin.</summary>
internal static class TimePassing
{
    internal static async Task PausesAsync()
    {
        await Task.Delay(0); // expect: RS0030 "clock of the options"
        await Task.Delay(TimeSpan.Zero); // expect: RS0030 "clock of the options"
        await Task.Delay(0, CancellationToken.None); // expect: RS0030 "clock of the options"
        await Task.Delay(TimeSpan.Zero, CancellationToken.None); // expect: RS0030 "clock of the options"
        await Task.Delay(TimeSpan.Zero, TimeProvider.System, CancellationToken.None);
    }

    internal static void Blocks()
    {
        Thread.Sleep(TimeSpan.Zero); // expect: RS0030 "Task.Delay with a clock"
    }

    internal static void Spins()
    {
        Thread.SpinWait(1); // expect: RS0030 "wait on a signal"
        _ = SpinWait.SpinUntil(static () => true, 0); // expect: RS0030 "wait on a signal"
    }
}

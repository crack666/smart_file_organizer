using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace SmartFileOrganizer.Desktop.Tests;

/// <summary>
/// The waits of these tests, for work that runs beside the window (previews, the filmstrip of ffmpeg, the database).
/// The limit only says when a test gives up, so it is far above what a busy machine needs: until 23.12.2026 most copies
/// counted 500 rounds of 10 ms, and nine slow starts of ffmpeg for a filmstrip took longer than that.
/// </summary>
internal static class Waiting
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>For an <c>[AvaloniaFact]</c>: runs what waits for the UI thread between two looks.</summary>
    public static Task Until(Func<bool> condition, Func<string>? state = null,
        [CallerArgumentExpression(nameof(condition))] string what = "") =>
        UntilAsync(condition, () => Dispatcher.UIThread.RunJobs(), state, what);

    /// <summary>For a plain <c>[Fact]</c>, which has no UI thread: touching the dispatcher there fails now and then with
    /// "Call from invalid thread", because it may run the work of another test.</summary>
    public static Task UntilWithoutUi(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string what = "") =>
        UntilAsync(condition, () => { }, null, what);

    private static async Task UntilAsync(Func<bool> condition, Action between, Func<string>? state, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Limit, $"not met within {Limit.TotalSeconds:F0} s: {what} {state?.Invoke()}");
            between();
            await Task.Delay(10);
        }
    }
}

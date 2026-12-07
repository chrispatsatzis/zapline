using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Zapline.App.ViewModels;

/// <summary>
/// Remote-control style channel number entry: digits accumulate (max 4) and commit after a pause, or at once on Enter.
/// </summary>
public sealed partial class NumberEntry(TimeSpan timeout, TimeProvider? time = null) : ObservableObject
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private CancellationTokenSource? _cts;

    public event Action<int>? Committed;

    [ObservableProperty]
    public partial string? Text { get; set; }

    public bool IsActive => Text is not null;

    public void Append(int digit)
    {
        Text = Text is { Length: < 4 } current ? current + digit.ToString(CultureInfo.InvariantCulture) : digit.ToString(CultureInfo.InvariantCulture);
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        _ = CommitLaterAsync(cts.Token);
    }

    public void CommitNow()
    {
        _cts?.Cancel();
        var text = Text;
        Text = null;
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
        {
            Committed?.Invoke(n);
        }
    }

    public void Cancel()
    {
        _cts?.Cancel();
        Text = null;
    }

    private async Task CommitLaterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(timeout, _time, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested)
        {
            return; // cancelled or superseded just as the delay finished: a stale timer must not commit
        }

        CommitNow();
    }
}

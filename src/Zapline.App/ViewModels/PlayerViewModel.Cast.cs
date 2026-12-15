using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services.Casting;

namespace Zapline.App.ViewModels;

public sealed partial class PlayerViewModel
{
    private CastPlayer? Cast => _player as CastPlayer;

    public bool CanShowCast => Cast is not null;
    public bool HasCastDevice => Cast?.Device is not null;
    public bool IsOnPc => !HasCastDevice;

    [ObservableProperty]
    public partial string? CastMessage { get; set; }

    [ObservableProperty]
    internal partial IReadOnlyList<CastDevice> CastDevices { get; set; } = [];

    private void OnCastOutputChanged(string? message)
    {
        CastMessage = message;
        OnPropertyChanged(nameof(HasCastDevice));
        OnPropertyChanged(nameof(IsOnPc));
        Apply(_player.Status);
    }

    [RelayCommand]
    private async Task FindCastDevicesAsync(CancellationToken cancellation)
    {
        if (Cast is not { Device: null, Current: { } request })
        {
            if (!HasCastDevice)
                CastMessage = "Start playing a channel, movie, or episode to cast it.";
            return;
        }

        CastDevices = [];
        if (!CastRelay.Supports(request))
        {
            CastMessage = "This stream format is unavailable on Google Cast.";
            return;
        }

        CastMessage = "Looking for TVs…";
        try
        {
            CastDevices = await CastConnection.DiscoverAsync(cancellation);
            CastMessage = CastDevices.Count == 0 ? "No Google Cast TVs found on this network." : null;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            CastMessage = null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CastMessage = "Couldn't look for TVs on this network.";
        }
    }

    [RelayCommand]
    private async Task ConnectCastAsync(CastDevice device)
    {
        if (Cast is not { Current: { } request } cast || !CastRelay.Supports(request))
        {
            CastMessage = "Start a compatible stream to cast it.";
            return;
        }
        CastDevices = [];
        await cast.ConnectAsync(device);
    }

    [RelayCommand]
    private Task ReturnFromCastAsync() => Cast?.EndAsync(resumeLocal: true) ?? Task.CompletedTask;
}

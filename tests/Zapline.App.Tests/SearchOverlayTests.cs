using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Views;

namespace Zapline.App.Tests;

public sealed class SearchOverlayTests
{
    [AvaloniaFact]
    public async Task CtrlF_FromEveryPage_FocusesTheBox_EscCloses()
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        foreach (var show in new Func<Task>[]
                 {
                     () => { lib.Shell.ShowLiveCommand.Execute(null); return Task.CompletedTask; },
                     () => lib.Shell.ShowGuideCommand.ExecuteAsync(null),
                     () => lib.Shell.ShowMoviesCommand.ExecuteAsync(null),
                     () => lib.Shell.ShowFavoritesCommand.ExecuteAsync(null),
                 })
        {
            await show();
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            var box = window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "SearchBox");
            Assert.True(box.IsFocused);

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(lib.Shell.Search);
        }

        window.Close();
    }
}

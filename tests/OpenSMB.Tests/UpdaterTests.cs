using OpenSMB.UI.Services;
using Xunit;

namespace OpenSMB.Tests;

public sealed class UpdaterTests
{
    [Fact]
    public void SelectBestInstaller_PrefersSlimWhenGlobalDotNet8Exists()
    {
        var exes = new List<(string Name, string Url, long Size)>
        {
            ("OpenSMB-Setup.exe", "https://example.com/full.exe", 73_000_000),
            ("OpenSMB-Setup-Slim.exe", "https://example.com/slim.exe", 3_350_000)
        };
        var shas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OpenSMB-Setup.exe.sha256"] = "https://example.com/full.sha256",
            ["OpenSMB-Setup-Slim.exe.sha256"] = "https://example.com/slim.sha256"
        };

        var (name, url, _, shaUrl, isSlim) = GitHubUpdaterService.SelectBestInstaller(exes, shas, hasGlobalDotNet8Runtime: true);

        Assert.Equal("OpenSMB-Setup-Slim.exe", name);
        Assert.Equal("https://example.com/slim.exe", url);
        Assert.Equal("https://example.com/slim.sha256", shaUrl);
        Assert.True(isSlim);
    }

    [Fact]
    public void SelectBestInstaller_FallsBackToFullWhenGlobalDotNet8Missing()
    {
        var exes = new List<(string Name, string Url, long Size)>
        {
            ("OpenSMB-Setup.exe", "https://example.com/full.exe", 73_000_000),
            ("OpenSMB-Setup-Slim.exe", "https://example.com/slim.exe", 3_350_000)
        };
        var shas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OpenSMB-Setup.exe.sha256"] = "https://example.com/full.sha256",
            ["OpenSMB-Setup-Slim.exe.sha256"] = "https://example.com/slim.sha256"
        };

        var (name, url, _, shaUrl, isSlim) = GitHubUpdaterService.SelectBestInstaller(exes, shas, hasGlobalDotNet8Runtime: false);

        Assert.Equal("OpenSMB-Setup.exe", name);
        Assert.Equal("https://example.com/full.exe", url);
        Assert.Equal("https://example.com/full.sha256", shaUrl);
        Assert.False(isSlim);
    }

    [Fact]
    public void UiLayoutPreferences_RoundTripsColumnWidths_AndClampsWindowBounds()
    {
        var cols = new List<ColumnWidthPref>
        {
            new(215.5, System.Windows.Controls.DataGridLengthUnitType.Pixel),
            new(1.5, System.Windows.Controls.DataGridLengthUnitType.Star)
        };

        var json = UiLayoutPreferences.SerializeColumnWidths(cols);
        var restored = UiLayoutPreferences.DeserializeColumnWidths(json);

        Assert.NotNull(restored);
        Assert.Equal(2, restored!.Count);
        Assert.Equal(215.5, restored[0].Value);
        Assert.Equal(System.Windows.Controls.DataGridLengthUnitType.Pixel, restored[0].UnitType);
        Assert.Equal(1.5, restored[1].Value);
        Assert.Equal(System.Windows.Controls.DataGridLengthUnitType.Star, restored[1].UnitType);

        // Window larger or off-screen gets clamped safely inside virtual screen
        var clamped = UiLayoutPreferences.ClampWindowBounds(
            new WindowBoundsPref(500, 400, 99999, -500, true),
            minWidth: 980,
            minHeight: 660,
            virtualLeft: 0,
            virtualTop: 0,
            virtualWidth: 1920,
            virtualHeight: 1080);

        Assert.Equal(980, clamped.Width);
        Assert.Equal(660, clamped.Height);
        Assert.InRange(clamped.Left!.Value, -780, 1720);
        Assert.InRange(clamped.Top!.Value, 0, 960);
        Assert.True(clamped.IsMaximized);
    }

    [Fact]
    public void ApplyRightClickSelection_WorksForSingleAndExtendedGridsWithoutCrashing()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var items = new[] { "alice", "bob", "charlie" };
                var singleGrid = new System.Windows.Controls.DataGrid
                {
                    SelectionMode = System.Windows.Controls.DataGridSelectionMode.Single,
                    ItemsSource = items,
                    Width = 300,
                    Height = 200
                };
                var extendedGrid = new System.Windows.Controls.DataGrid
                {
                    SelectionMode = System.Windows.Controls.DataGridSelectionMode.Extended,
                    ItemsSource = items,
                    Width = 300,
                    Height = 200
                };

                var host = new System.Windows.Window
                {
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None,
                    Width = 320,
                    Height = 420,
                    Left = -32000,
                    Top = -32000,
                    Content = new System.Windows.Controls.StackPanel
                    {
                        Children = { singleGrid, extendedGrid }
                    }
                };

                host.Show();
                host.UpdateLayout();
                try
                {
                    var sRow0 = (System.Windows.Controls.DataGridRow)singleGrid.ItemContainerGenerator.ContainerFromIndex(0);
                    var sRow1 = (System.Windows.Controls.DataGridRow)singleGrid.ItemContainerGenerator.ContainerFromIndex(1);

                    // Previously crashed with InvalidOperationException in Single mode
                    OpenSMB.UI.MainWindow.ApplyRightClickSelection(singleGrid, sRow0);
                    Assert.Equal("alice", singleGrid.SelectedItem);

                    OpenSMB.UI.MainWindow.ApplyRightClickSelection(singleGrid, sRow1);
                    Assert.Equal("bob", singleGrid.SelectedItem);

                    OpenSMB.UI.MainWindow.ApplyRightClickSelection(singleGrid, null);
                    Assert.Null(singleGrid.SelectedItem);

                    // Extended mode clears multi-select on unselected row click, preserves on selected row click
                    var eRow0 = (System.Windows.Controls.DataGridRow)extendedGrid.ItemContainerGenerator.ContainerFromIndex(0);
                    var eRow1 = (System.Windows.Controls.DataGridRow)extendedGrid.ItemContainerGenerator.ContainerFromIndex(1);
                    var eRow2 = (System.Windows.Controls.DataGridRow)extendedGrid.ItemContainerGenerator.ContainerFromIndex(2);

                    extendedGrid.SelectedItems.Add("alice");
                    extendedGrid.SelectedItems.Add("bob");

                    OpenSMB.UI.MainWindow.ApplyRightClickSelection(extendedGrid, eRow0);
                    Assert.Equal(2, extendedGrid.SelectedItems.Count);

                    OpenSMB.UI.MainWindow.ApplyRightClickSelection(extendedGrid, eRow2);
                    Assert.Single(extendedGrid.SelectedItems);
                    Assert.Equal("charlie", extendedGrid.SelectedItem);
                    Assert.False(eRow1.IsSelected);
                }
                finally
                {
                    host.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }
}

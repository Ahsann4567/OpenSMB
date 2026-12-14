using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace OpenSMB.UI.Services;

public sealed record ColumnWidthPref(double Value, DataGridLengthUnitType UnitType);

public sealed record WindowBoundsPref(double Width, double Height, double? Left, double? Top, bool IsMaximized);

/// <summary>
/// Persists and restores MainWindow geometry and DataGrid column widths per Windows user under HKCU\Software\OpenSMB.
/// </summary>
public static class UiLayoutPreferences
{
    private const string RegistryPrefsPath = @"Software\OpenSMB";
    private const string ValWindowWidth = "WindowWidth";
    private const string ValWindowHeight = "WindowHeight";
    private const string ValWindowLeft = "WindowLeft";
    private const string ValWindowTop = "WindowTop";
    private const string ValWindowMaximized = "WindowMaximized";
    private const string ColPrefix = "GridCols_";

    public static WindowBoundsPref? LoadWindowBounds(
        double minWidth,
        double minHeight,
        double virtualLeft,
        double virtualTop,
        double virtualWidth,
        double virtualHeight)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPrefsPath);
            if (key is null) return null;

            if (!TryParseDouble(key.GetValue(ValWindowWidth), out double w) ||
                !TryParseDouble(key.GetValue(ValWindowHeight), out double h))
            {
                return null;
            }

            double? left = TryParseDouble(key.GetValue(ValWindowLeft), out double l) ? l : null;
            double? top = TryParseDouble(key.GetValue(ValWindowTop), out double t) ? t : null;
            bool isMax = key.GetValue(ValWindowMaximized) is int maxFlag && maxFlag == 1;

            return ClampWindowBounds(
                new WindowBoundsPref(w, h, left, top, isMax),
                minWidth,
                minHeight,
                virtualLeft,
                virtualTop,
                virtualWidth,
                virtualHeight);
        }
        catch
        {
            return null;
        }
    }

    public static WindowBoundsPref ClampWindowBounds(
        WindowBoundsPref raw,
        double minWidth,
        double minHeight,
        double virtualLeft,
        double virtualTop,
        double virtualWidth,
        double virtualHeight)
    {
        double maxW = Math.Max(minWidth, virtualWidth > 0 ? virtualWidth : 7680);
        double maxH = Math.Max(minHeight, virtualHeight > 0 ? virtualHeight : 4320);

        double w = Math.Clamp(double.IsNaN(raw.Width) ? minWidth : raw.Width, minWidth, maxW);
        double h = Math.Clamp(double.IsNaN(raw.Height) ? minHeight : raw.Height, minHeight, maxH);

        double? left = raw.Left;
        double? top = raw.Top;

        if (left.HasValue && top.HasValue && virtualWidth > 0 && virtualHeight > 0)
        {
            double maxLeft = virtualLeft + virtualWidth - Math.Min(w, 200);
            double maxTop = virtualTop + virtualHeight - Math.Min(h, 120);
            left = Math.Clamp(left.Value, virtualLeft - w + 200, maxLeft);
            top = Math.Clamp(top.Value, virtualTop, maxTop);
        }

        return new WindowBoundsPref(w, h, left, top, raw.IsMaximized);
    }

    public static void SaveWindowBounds(Window window)
    {
        try
        {
            var isMax = window.WindowState == WindowState.Maximized;
            var rect = window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.Width, window.Height)
                : window.RestoreBounds;

            if (rect.Width < window.MinWidth || rect.Height < window.MinHeight ||
                double.IsNaN(rect.Width) || double.IsNaN(rect.Height))
            {
                return;
            }

            using var key = Registry.CurrentUser.CreateSubKey(RegistryPrefsPath);
            key.SetValue(ValWindowWidth, rect.Width.ToString("R", CultureInfo.InvariantCulture), RegistryValueKind.String);
            key.SetValue(ValWindowHeight, rect.Height.ToString("R", CultureInfo.InvariantCulture), RegistryValueKind.String);
            if (!double.IsNaN(rect.Left) && !double.IsNaN(rect.Top) && !double.IsInfinity(rect.Left) && !double.IsInfinity(rect.Top))
            {
                key.SetValue(ValWindowLeft, rect.Left.ToString("R", CultureInfo.InvariantCulture), RegistryValueKind.String);
                key.SetValue(ValWindowTop, rect.Top.ToString("R", CultureInfo.InvariantCulture), RegistryValueKind.String);
            }
            key.SetValue(ValWindowMaximized, isMax ? 1 : 0, RegistryValueKind.DWord);
        }
        catch
        {
            // Registry preferences should never disrupt UI lifetime
        }
    }

    public static void SaveGridColumns(string gridKey, DataGrid grid)
    {
        if (string.IsNullOrWhiteSpace(gridKey) || grid.Columns.Count == 0) return;

        try
        {
            var prefs = grid.Columns
                .Select(c => new ColumnWidthPref(c.Width.Value, c.Width.UnitType))
                .ToList();
            var json = SerializeColumnWidths(prefs);

            using var key = Registry.CurrentUser.CreateSubKey(RegistryPrefsPath);
            key.SetValue(ColPrefix + gridKey, json, RegistryValueKind.String);
        }
        catch
        {
            // Ignore transient registry write errors
        }
    }

    public static bool RestoreGridColumns(string gridKey, DataGrid grid)
    {
        if (string.IsNullOrWhiteSpace(gridKey) || grid.Columns.Count == 0) return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPrefsPath);
            var raw = key?.GetValue(ColPrefix + gridKey) as string;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var prefs = DeserializeColumnWidths(raw);
            if (prefs is null || prefs.Count != grid.Columns.Count) return false;

            for (int i = 0; i < grid.Columns.Count; i++)
            {
                var col = grid.Columns[i];
                if (!col.CanUserResize) continue;

                var p = prefs[i];
                if (p.UnitType == DataGridLengthUnitType.Pixel && p.Value >= Math.Max(24, col.MinWidth))
                {
                    col.Width = new DataGridLength(p.Value, DataGridLengthUnitType.Pixel);
                }
                else if (p.UnitType == DataGridLengthUnitType.Star && p.Value > 0)
                {
                    col.Width = new DataGridLength(p.Value, DataGridLengthUnitType.Star);
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void ClearGridColumns(string gridKey)
    {
        if (string.IsNullOrWhiteSpace(gridKey)) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPrefsPath);
            key.DeleteValue(ColPrefix + gridKey, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public static string SerializeColumnWidths(IReadOnlyList<ColumnWidthPref> widths)
    {
        var compact = widths.Select(w => new SerializedCol { V = w.Value, U = (int)w.UnitType }).ToList();
        return JsonSerializer.Serialize(compact);
    }

    public static List<ColumnWidthPref>? DeserializeColumnWidths(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var items = JsonSerializer.Deserialize<List<SerializedCol>>(json);
            if (items is null) return null;
            return items
                .Select(x => new ColumnWidthPref(x.V, Enum.IsDefined(typeof(DataGridLengthUnitType), x.U)
                    ? (DataGridLengthUnitType)x.U
                    : DataGridLengthUnitType.Pixel))
                .ToList();
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseDouble(object? raw, out double value)
    {
        value = 0;
        return raw is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private sealed class SerializedCol
    {
        public double V { get; set; }
        public int U { get; set; }
    }
}

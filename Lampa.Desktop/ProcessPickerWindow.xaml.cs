using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lampa.Desktop.Services;

namespace Lampa.Desktop;

public partial class ProcessPickerWindow : System.Windows.Controls.UserControl
{
    public sealed class ProcessItem
    {
        public required string Name { get; init; }
        public required string Path { get; init; }
        public ImageSource? Icon { get; init; }
        public bool IsSelected { get; set; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _selectedPaths;
    public List<string> SelectedPaths { get; private set; } = [];
    public bool AppsOnlyThroughVpn { get; private set; }

    public ProcessPickerWindow(IEnumerable<string>? selectedPaths = null, bool appsOnlyThroughVpn = false)
    {
        InitializeComponent();
        AppsOnlyThroughVpn = appsOnlyThroughVpn;
        _selectedPaths = (selectedPaths ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        RenderMode();
        ProcessesList.ItemsSource = _selectedPaths.Select(path => new ProcessItem { Name = Path.GetFileNameWithoutExtension(path), Path = path, IsSelected = true }).ToList();
        _ = LoadProcessesAsync();
    }

    private void BypassMode_Click(object sender, RoutedEventArgs e)
    {
        AppsOnlyThroughVpn = false;
        RenderMode();
    }

    private void OnlyVpnMode_Click(object sender, RoutedEventArgs e)
    {
        AppsOnlyThroughVpn = true;
        RenderMode();
    }

    private void RenderMode()
    {
        BypassModeBtn.Tag = AppsOnlyThroughVpn ? null : "active";
        OnlyVpnModeBtn.Tag = AppsOnlyThroughVpn ? "active" : null;
        ModeTitleText.Text = AppsOnlyThroughVpn ? "Только отмеченные через VPN" : "Приложения в обход VPN";
        ModeHintText.Text = AppsOnlyThroughVpn
            ? "Галочка — только эти приложения через VPN. Все остальные, включая игры, идут напрямую."
            : "Галочка — это приложение напрямую, мимо VPN. Сервер игры тогда не берёт пинг узла.";
    }

    public event Action<bool>? Completed;
    private bool _loading;
    private async Task LoadProcessesAsync()
    {
        if (_loading) return;
        _loading = true;
        var selected = _selectedPaths.ToArray();
        try
        {
            var items = await Task.Run(() =>
            {
                var paths = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
                foreach (var process in Process.GetProcesses())
                {
                    using (process)
                    {
                        try { var path = process.MainModule?.FileName; if (!string.IsNullOrWhiteSpace(path)) paths.Add(path); }
                        catch { }
                    }
                }
                return paths.Select(path => new ProcessItem
                {
                    Name = Path.GetFileNameWithoutExtension(path), Path = path,
                    Icon = IconFor(path), IsSelected = selected.Contains(path, StringComparer.OrdinalIgnoreCase)
                }).OrderByDescending(x => x.IsSelected).ThenBy(x => x.Name).ToList();
            });
            // Selection can change while the refresh is running.
            foreach (var item in items) item.IsSelected = _selectedPaths.Contains(item.Path);
        ProcessesList.ItemsSource = items;
        }
        catch (Exception ex) { ModeHintText.Text = "Не удалось обновить процессы. Сохранённый выбор доступен. " + ex.Message; }
        finally { _loading = false; }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadProcessesAsync();

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        SelectedPaths = _selectedPaths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        Completed?.Invoke(true);
    }

    private void ProcessCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox checkBox || checkBox.DataContext is not ProcessItem item) return;
        item.IsSelected = checkBox.IsChecked == true;
        if (item.IsSelected) _selectedPaths.Add(item.Path);
        else _selectedPaths.Remove(item.Path);
    }

    private static ImageSource? IconFor(string path)
    {
        if (IconCache.TryGetValue(path, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is not null)
            {
                image = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
            }
        }
        catch
        {
            image = null;
        }

        if (IconCache.Count >= 512) IconCache.Clear();
        IconCache[path] = image;
        return image;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Completed?.Invoke(false);
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace IPTVPlayer.Windows;

public partial class MainWindow : Window
{
    private readonly HttpClient _httpClient;
    private readonly AccountStore _accountStore = new();
    private readonly ObservableCollection<IptvChannel> _visibleChannels = new();
    private readonly List<IptvChannel> _allChannels = new();
    private readonly CancellationTokenSource _shutdown = new();

    private LibVLC? _libVlc;
    private MediaPlayer? _mediaPlayer;
    private CatalogFilter _filter = CatalogFilter.All;
    private string _sportGroup = string.Empty;
    private IptvChannel? _currentChannel;
    private readonly DispatcherTimer _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private bool _videoFullscreen;
    private WindowState _previousWindowState = WindowState.Normal;
    private WindowStyle _previousWindowStyle = WindowStyle.SingleBorderWindow;
    private Point _lastPlayerCursorPosition;
    private DateTime _lastPlayerCursorMoveUtc = DateTime.MinValue;
    private bool _hasPlayerCursorPosition;
    private int _lastNonZeroVolume = 80;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    public MainWindow()
    {
        InitializeComponent();

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("VLC/3.0 LibVLC/3.0 IPTVPlayerWindows/1.0");

        ChannelList.ItemsSource = _visibleChannels;
        RefreshSavedAccounts();

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        _hoverTimer.Tick += (_, _) => UpdatePlayerControlsVisibility();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Core.Initialize();
            _libVlc = new LibVLC("--network-caching=1500");
            _mediaPlayer = new MediaPlayer(_libVlc) { Volume = 80 };
            VideoView.MediaPlayer = _mediaPlayer;
            UpdateMuteButton();
            _hoverTimer.Start();
        }
        catch (Exception ex)
        {
            SetLoginStatus("Oynatıcı başlatılamadı: " + ex.Message);
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _hoverTimer.Stop();
        _shutdown.Cancel();
        try { _mediaPlayer?.Stop(); } catch { }
        VideoView.MediaPlayer = null;
        _mediaPlayer?.Dispose();
        _libVlc?.Dispose();
        _httpClient.Dispose();
        _shutdown.Dispose();
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
        => await LoginAsync(ServerBox.Text, UsernameBox.Text, PasswordBox.Password);

    private async void SavedAccount_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is SavedAccount account)
            await LoginAsync(account.Server, account.Username, account.Password);
    }

    private void RefreshSavedAccounts()
    {
        List<SavedAccount> accounts = _accountStore.Load();
        SavedAccountsList.ItemsSource = accounts;
        SavedAccountsPanel.Visibility = accounts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearSavedAccounts_Click(object sender, RoutedEventArgs e)
    {
        MessageBoxResult answer = MessageBox.Show(
            "Bu Windows kullanıcısına kaydedilmiş tüm IPTV hesapları silinsin mi?",
            "Kayıtlı hesapları sil",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes)
            return;

        _accountStore.Clear();
        RefreshSavedAccounts();
        SetLoginStatus("Kayıtlı hesaplar bu bilgisayardan silindi. Kendi hesap bilgilerinizle giriş yapabilirsiniz.");
    }

    private async Task LoginAsync(string server, string username, string password)
    {
        server = server.Trim().TrimEnd('/');
        username = username.Trim();

        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            SetLoginStatus("Sunucu, kullanıcı adı ve şifre gerekli.");
            return;
        }

        try
        {
            SetLoginStatus("Hesap doğrulanıyor...");
            string apiUrl = $"{server}/player_api.php?username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}";
            using HttpResponseMessage apiResponse = await _httpClient.GetAsync(apiUrl, _shutdown.Token);
            apiResponse.EnsureSuccessStatusCode();
            string apiText = await apiResponse.Content.ReadAsStringAsync(_shutdown.Token);
            if (!apiText.Contains("\"auth\":1", StringComparison.OrdinalIgnoreCase) &&
                !apiText.Contains("\"auth\": 1", StringComparison.OrdinalIgnoreCase))
            {
                SetLoginStatus("Giriş başarısız. Hesap bilgilerini kontrol edin.");
                return;
            }

            SetLoginStatus("Kanal listesi yükleniyor...");
            string playlistUrl = $"{server}/get.php?username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}&type=m3u_plus&output=ts";
            using HttpResponseMessage playlistResponse = await _httpClient.GetAsync(playlistUrl, HttpCompletionOption.ResponseHeadersRead, _shutdown.Token);
            playlistResponse.EnsureSuccessStatusCode();
            await using Stream stream = await playlistResponse.Content.ReadAsStreamAsync(_shutdown.Token);
            List<IptvChannel> parsed = await M3uParser.ParseAsync(stream, _shutdown.Token);

            if (parsed.Count == 0)
            {
                SetLoginStatus("Liste geldi ancak kanal bulunamadı.");
                return;
            }

            _allChannels.Clear();
            _allChannels.AddRange(parsed);
            _accountStore.SaveSuccessful(new SavedAccount { Server = server, Username = username, Password = password });
            RefreshSavedAccounts();

            ServerBox.Clear();
            UsernameBox.Clear();
            PasswordBox.Clear();

            LoginView.Visibility = Visibility.Collapsed;
            MainView.Visibility = Visibility.Visible;

            _filter = CatalogFilter.Sport;
            SportTabs.Visibility = Visibility.Visible;
            ApplyFilters();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetLoginStatus("Yükleme hatası: " + ex.Message);
        }
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        string tag = (sender as Button)?.Tag?.ToString() ?? "All";
        _filter = Enum.TryParse(tag, out CatalogFilter parsed) ? parsed : CatalogFilter.All;
        SportTabs.Visibility = _filter == CatalogFilter.Sport ? Visibility.Visible : Visibility.Collapsed;
        if (_filter != CatalogFilter.Sport)
            _sportGroup = string.Empty;
        ApplyFilters();
    }

    private void SportGroup_Click(object sender, RoutedEventArgs e)
    {
        _sportGroup = (sender as Button)?.Tag?.ToString() ?? string.Empty;
        _filter = CatalogFilter.Sport;
        ApplyFilters();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilters();

    private void ApplyFilters()
    {
        string search = SearchBox.Text.Trim();
        IEnumerable<IptvChannel> query = _allChannels;

        query = _filter switch
        {
            CatalogFilter.Sport => query.Where(IsSport),
            CatalogFilter.Movie => query.Where(x => ContainsAny(x.Group, "film", "movie", "sinema", "vod")),
            CatalogFilter.Series => query.Where(x => ContainsAny(x.Group, "dizi", "series", "tv show")),
            CatalogFilter.Live => query.Where(x => !ContainsAny(x.Group, "film", "movie", "sinema", "vod", "dizi", "series")),
            _ => query
        };

        if (_filter == CatalogFilter.Sport && !string.IsNullOrWhiteSpace(_sportGroup))
        {
            query = query.Where(x =>
                x.Name.Contains(_sportGroup, StringComparison.OrdinalIgnoreCase) ||
                x.Group.Contains(_sportGroup, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(x =>
                x.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                x.Group.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        _visibleChannels.Clear();
        foreach (IptvChannel channel in query.Take(5000))
            _visibleChannels.Add(channel);
    }

    private static bool IsSport(IptvChannel channel)
        => ContainsAny(channel.Name + " " + channel.Group,
            "spor", "sport", "bein", "s sport", "tivibu", "tabii", "exxen", "eurosport", "trt spor", "a spor", "d-smart");

    private static bool ContainsAny(string text, params string[] words)
        => words.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

    private void ChannelList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => PlaySelectedChannel();

    private void PlaySelectedChannel()
    {
        if (ChannelList.SelectedItem is not IptvChannel channel || _libVlc is null || _mediaPlayer is null)
            return;

        try
        {
            using var media = new Media(_libVlc, new Uri(channel.Url));
            media.AddOption(":network-caching=1500");
            media.AddOption(":http-reconnect");
            _mediaPlayer.Play(media);
            _currentChannel = channel;
            SidebarNowPlayingText.Text = channel.Name;
        }
        catch (Exception ex)
        {
            SidebarNowPlayingText.Text = "Kanal açılamadı: " + ex.Message;
        }
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void TogglePlayPause()
    {
        if (_mediaPlayer is null)
            return;

        if (_mediaPlayer.IsPlaying)
            _mediaPlayer.Pause();
        else
            _mediaPlayer.Play();
    }

    private void Rewind_Click(object sender, RoutedEventArgs e) => SeekBy(-10_000);
    private void Forward_Click(object sender, RoutedEventArgs e) => SeekBy(10_000);

    private void SeekBy(long deltaMs)
    {
        if (_mediaPlayer is null)
            return;

        try
        {
            long current = _mediaPlayer.Time;
            long target = Math.Max(0, current + deltaMs);
            if (_mediaPlayer.Length > 0)
                target = Math.Min(target, _mediaPlayer.Length - 250);
            _mediaPlayer.Time = target;
        }
        catch
        {
            // Bazı canlı yayınlar seek desteklemez.
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_mediaPlayer is not null)
        {
            _mediaPlayer.Volume = (int)e.NewValue;
            if (e.NewValue > 0)
                _lastNonZeroVolume = (int)e.NewValue;
            UpdateMuteButton();
        }
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer is null)
            return;

        if (_mediaPlayer.Mute || _mediaPlayer.Volume == 0)
        {
            if (_mediaPlayer.Volume == 0)
            {
                int restoreVolume = Math.Max(1, _lastNonZeroVolume);
                VolumeSlider.Value = restoreVolume;
                _mediaPlayer.Volume = restoreVolume;
            }
            _mediaPlayer.Mute = false;
        }
        else
        {
            _mediaPlayer.Mute = true;
        }

        UpdateMuteButton();
    }

    private void UpdateMuteButton()
    {
        if (_mediaPlayer is not null)
            MuteButton.Content = (_mediaPlayer.Mute || _mediaPlayer.Volume == 0) ? "🔇" : "🔊";
    }

    private void Popout_Click(object sender, RoutedEventArgs e)
    {
        if (_libVlc is null || _currentChannel is null)
            return;

        try { _mediaPlayer?.Stop(); } catch { }
        SidebarNowPlayingText.Text = "Ayrı pencerede oynatılıyor";

        var window = new PlayerWindow(_libVlc, _currentChannel);
        window.Show();
    }

    private void UpdatePlayerControlsVisibility()
    {
        if (MainView.Visibility != Visibility.Visible || !PlayerHost.IsVisible || !GetCursorPos(out NativePoint p))
        {
            PlayerControls.Visibility = Visibility.Collapsed;
            _hasPlayerCursorPosition = false;
            return;
        }

        try
        {
            Point local = PlayerHost.PointFromScreen(new Point(p.X, p.Y));
            bool inside = local.X >= 0 && local.Y >= 0 &&
                          local.X <= PlayerHost.ActualWidth && local.Y <= PlayerHost.ActualHeight;

            if (!inside)
            {
                PlayerControls.Visibility = Visibility.Collapsed;
                _hasPlayerCursorPosition = false;
                return;
            }

            bool cursorMoved = !_hasPlayerCursorPosition ||
                Math.Abs(local.X - _lastPlayerCursorPosition.X) > 1 ||
                Math.Abs(local.Y - _lastPlayerCursorPosition.Y) > 1;

            if (cursorMoved)
            {
                _lastPlayerCursorPosition = local;
                _lastPlayerCursorMoveUtc = DateTime.UtcNow;
                _hasPlayerCursorPosition = true;
                PlayerControls.Visibility = Visibility.Visible;
            }
            else if (DateTime.UtcNow - _lastPlayerCursorMoveUtc >= TimeSpan.FromSeconds(2))
            {
                PlayerControls.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            PlayerControls.Visibility = Visibility.Collapsed;
            _hasPlayerCursorPosition = false;
        }
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ChannelList.IsKeyboardFocusWithin)
        {
            PlaySelectedChannel();
            e.Handled = true;
        }
        else if (e.Key == Key.Space)
        {
            TogglePlayPause();
            e.Handled = true;
        }
        else if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _videoFullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
    }

    private void ToggleFullscreen()
    {
        if (!_videoFullscreen)
        {
            _previousWindowState = WindowState;
            _previousWindowStyle = WindowStyle;

            SidebarPanel.Visibility = Visibility.Collapsed;
            SidebarColumn.Width = new GridLength(0);
            HeaderPanel.Visibility = Visibility.Collapsed;
            SportTabs.Visibility = Visibility.Collapsed;
            ChannelList.Visibility = Visibility.Collapsed;
            ChannelColumn.Width = new GridLength(0);
            PlayerColumn.Width = new GridLength(1, GridUnitType.Star);

            MainView.Margin = new Thickness(0);
            PlayerHost.Margin = new Thickness(0);

            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _videoFullscreen = true;
            _hasPlayerCursorPosition = false;
            PlayerControls.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowStyle = _previousWindowStyle;
            WindowState = _previousWindowState;

            SidebarPanel.Visibility = Visibility.Visible;
            SidebarColumn.Width = new GridLength(275);
            HeaderPanel.Visibility = Visibility.Visible;
            ChannelList.Visibility = Visibility.Visible;
            ChannelColumn.Width = new GridLength(0.92, GridUnitType.Star);
            PlayerColumn.Width = new GridLength(1.55, GridUnitType.Star);

            SportTabs.Visibility = _filter == CatalogFilter.Sport ? Visibility.Visible : Visibility.Collapsed;
            MainView.Margin = new Thickness(16);
            PlayerHost.Margin = new Thickness(12, 0, 0, 0);
            _videoFullscreen = false;
            _hasPlayerCursorPosition = false;
            PlayerControls.Visibility = Visibility.Collapsed;
        }
    }

    private void SetLoginStatus(string message)
    {
        LoginStatusText.Text = message;
    }
}
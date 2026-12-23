using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScrcpyZ;

public partial class MainWindow : Window
{
    readonly Settings _s = Settings.Load();
    readonly ObservableCollection<DeviceInfo> _devices = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    string? _scrcpyDir;
    bool _scanning, _autoLaunched, _serverStarted, _launching;
    string? _currentKey;
    Process? _scrcpy;
    string? _currentSerial;
    TrayIcon? _tray;
    DateTime _nextAutoTry = DateTime.MinValue;
    DateTime _nextNetSearch = DateTime.MinValue;
    bool _forceSearch;
    DateTime _lastRetry = DateTime.MinValue;
    readonly HashSet<string> _remembered = new();

    string Adb => _scrcpyDir != null && File.Exists(Path.Combine(_scrcpyDir, "adb.exe"))
        ? Path.Combine(_scrcpyDir, "adb.exe")
        : "adb";

    public MainWindow()
    {
        InitializeComponent();
        DeviceList.ItemsSource = _devices;
        LoadOptions();

        _timer.Tick += async (_, _) =>
        {
            if (ChkAutoRefresh.IsChecked == true) await RefreshAsync();
        };
        Loaded += async (_, _) =>
        {
            LocateScrcpy();
            await RefreshAsync();
            _timer.Start();
        };
        Closing += (_, _) => { SaveOptions(); _tray?.Dispose(); _tray = null; };
        StateChanged += (_, _) =>
        {
            // minimizovanje dok scrcpy radi → u tray
            if (WindowState == WindowState.Minimized && ScrcpyRunning && ChkTray.IsChecked == true)
                HideToTray();
        };
    }

    // ---------- Podešavanja ----------

    void LoadOptions()
    {
        ChkScreenOff.IsChecked = _s.ScreenOff;
        ChkStayAwake.IsChecked = _s.StayAwake;
        ChkNoAudio.IsChecked = _s.NoAudio;
        ChkOnTop.IsChecked = _s.OnTop;
        ChkFullscreen.IsChecked = _s.Fullscreen;
        TxtMaxSize.Text = _s.MaxSize.ToString();
        TxtBitrate.Text = _s.Bitrate.ToString();
        TxtExtra.Text = _s.Extra;
        ChkAutoConnect.IsChecked = _s.AutoConnect;
        ChkAutoRefresh.IsChecked = _s.AutoRefresh;
        ChkAutoUnlock.IsChecked = _s.AutoUnlock;
        ChkTray.IsChecked = _s.TrayAfterConnect;
        PinBox.Password = _s.Pin;
        if (_s.LockType == "pattern") RbPattern.IsChecked = true; else RbPin.IsChecked = true;
        UpdateLockUi();
        SyncSegments();
    }

    // Rezolucija i kvalitet se biraju segmentnim dugmićima; vrednost se čuva u (skrivenim) TxtMaxSize/TxtBitrate
    void SyncSegments()
    {
        foreach (var rb in new[] { RbRes0, RbRes1920, RbRes1280, RbRes1024 })
            rb.IsChecked = (string)rb.Tag == TxtMaxSize.Text.Trim();
        foreach (var rb in new[] { RbBr4, RbBr8, RbBr16 })
            rb.IsChecked = (string)rb.Tag == TxtBitrate.Text.Trim();
    }

    void Res_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && TxtMaxSize != null) TxtMaxSize.Text = (string)rb.Tag;
    }

    void Bitrate_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && TxtBitrate != null) TxtBitrate.Text = (string)rb.Tag;
    }

    // ---------- Prikaz: glavni ekran / podešavanja ----------

    void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        MainView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
    }

    void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        SaveOptions();
        SettingsView.Visibility = Visibility.Collapsed;
        MainView.Visibility = Visibility.Visible;
    }

    void BtnTrayNow_Click(object sender, RoutedEventArgs e) => HideToTray();

    void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        if (BtnAdd.ContextMenu == null) return;
        BtnAdd.ContextMenu.PlacementTarget = BtnAdd;
        BtnAdd.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        BtnAdd.ContextMenu.IsOpen = true;
    }

    void DeviceList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateHero();

    static SolidColorBrush Hex(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    /// <summary>Glavna kartica prikazuje izabrani telefon.</summary>
    void UpdateHero()
    {
        if (HeroName == null) return;
        var d = DeviceList.SelectedItem as DeviceInfo;
        if (d == null)
        {
            HeroName.Text = _s.Known.Count > 0 ? "Telefon nije pronađen" : "Nema telefona";
            StarBtn.Visibility = Visibility.Collapsed;
            SetPill("#F1F5F9", "#94A3B8", "#475569", "Uključi Wireless debugging na telefonu (ista Wi-Fi mreža)");
            BtnConnect.IsEnabled = false;
            return;
        }
        HeroName.Text = d.Name;
        StarBtn.Visibility = Visibility.Visible;
        StarBtn.Content = d.IsFavorite ? "\uE735" : "\uE734"; // pun / prazan
        string where = (d.IsUsb ? "USB" : "Wi-Fi") + (d.AddressText.Length > 0 && !d.IsUsb ? " · " + d.AddressText : "");
        switch (d.State)
        {
            case "device": SetPill("#ECFDF5", "#10B981", "#065F46", "Povezan preko " + where); break;
            case "available": SetPill("#EEF4FF", "#3B82F6", "#1E40AF", "Dostupan · " + where); break;
            case "unauthorized": SetPill("#FFFBEB", "#F59E0B", "#92400E", "Potvrdi „Allow USB debugging“ na telefonu"); break;
            default: SetPill("#F1F5F9", "#94A3B8", "#475569", d.StatusText + " · " + where); break;
        }
        BtnConnect.IsEnabled = !_launching;
    }

    void SetPill(string bg, string dot, string fg, string text)
    {
        HeroPill.Background = Hex(bg);
        HeroDot.Fill = Hex(dot);
        HeroStatus.Foreground = Hex(fg);
        HeroStatus.Text = text;
    }

    enum Step { Idle, Run, Ok, Fail }

    /// <summary>Kartica "Traženje telefona": stanje jednog od 4 koraka.</summary>
    void SetStep(int i, Step st, string note)
    {
        var dots = new[] { StepDot0, StepDot1, StepDot2, StepDot3 };
        var marks = new[] { StepMark0, StepMark1, StepMark2, StepMark3 };
        var notes = new[] { StepNote0, StepNote1, StepNote2, StepNote3 };
        var (bg, fg, mark) = st switch
        {
            Step.Ok => ("#ECFDF5", "#047857", "✓"),
            Step.Fail => ("#FEF2F2", "#B91C1C", "×"),
            Step.Run => ("#EEF4FF", "#2563EB", "…"),
            _ => ("#F1F5F9", "#64748B", (i + 1).ToString())
        };
        dots[i].Background = Hex(bg);
        marks[i].Foreground = Hex(fg);
        marks[i].Text = mark;
        notes[i].Text = note;
    }

    void UpdateLockUi()
    {
        bool pattern = RbPattern.IsChecked == true;
        PatternPanel.IsEnabled = pattern;
        PinBox.IsEnabled = !pattern;
        int n = _s.Pattern.Length;
        PatternStatus.Text = n >= 4 ? $"Šablon je podešen ({n} tačaka)." : "Šablon nije podešen.";
    }

    void LockType_Changed(object sender, RoutedEventArgs e)
    {
        if (PatternPanel == null || PinBox == null) return; // tokom InitializeComponent
        UpdateLockUi();
    }

    void BtnPattern_Click(object sender, RoutedEventArgs e)
    {
        SaveOptions();
        var w = new PatternWindow(Adb, SelectedSerialAsync, _s) { Owner = this };
        if (w.ShowDialog() == true)
        {
            RbPattern.IsChecked = true;
            Status("Šablon je sačuvan.");
        }
        UpdateLockUi();
    }

    /// <summary>Serial izabranog telefona (povezuje ga ako treba), ili telefona u scrcpy-ju.</summary>
    async Task<string?> SelectedSerialAsync()
    {
        if (DeviceList.SelectedItem is DeviceInfo d) return await EnsureConnectedAsync(d);
        return ScrcpyRunning ? _currentSerial : null;
    }

    void SaveOptions()
    {
        _s.ScreenOff = ChkScreenOff.IsChecked == true;
        _s.StayAwake = ChkStayAwake.IsChecked == true;
        _s.NoAudio = ChkNoAudio.IsChecked == true;
        _s.OnTop = ChkOnTop.IsChecked == true;
        _s.Fullscreen = ChkFullscreen.IsChecked == true;
        _s.MaxSize = int.TryParse(TxtMaxSize.Text, out var ms) ? Math.Max(0, ms) : 0;
        _s.Bitrate = int.TryParse(TxtBitrate.Text, out var br) ? Math.Max(0, br) : 8;
        _s.Extra = TxtExtra.Text.Trim();
        _s.AutoConnect = ChkAutoConnect.IsChecked == true;
        _s.AutoRefresh = ChkAutoRefresh.IsChecked == true;
        _s.AutoUnlock = ChkAutoUnlock.IsChecked == true;
        _s.TrayAfterConnect = ChkTray.IsChecked == true;
        _s.Pin = PinBox.Password;
        _s.LockType = RbPattern.IsChecked == true ? "pattern" : "pin";
        _s.Save();
    }

    void LocateScrcpy()
    {
        _scrcpyDir = Proc.FindScrcpyDir(_s.ScrcpyFolder);
        ScrcpyPathText.Text = _scrcpyDir != null
            ? "scrcpy: " + _scrcpyDir
            : "scrcpy nije pronađen — izaberi folder (dugme „Folder scrcpy-ja…“) ili kopiraj ScrcpyZ u scrcpy folder.";
        _serverStarted = false;
    }

    void Status(string text)
    {
        if (StatusText.Text != text) Log.Write(text);
        StatusText.Text = text;
    }

    // ---------- Pretraga telefona ----------

    async Task RefreshAsync()
    {
        if (_scanning || _launching) return;
        if (_scrcpyDir == null && !AdbOnPath())
        {
            Status("adb nije pronađen. Izaberi folder u kom su scrcpy.exe i adb.exe.");
            return;
        }

        _scanning = true;
        try
        {
            if (!_serverStarted)
            {
                Status("Pokrećem adb…");
                await Proc.StartAdbServerAsync(Adb);
                _serverStarted = true;
            }

            var found = await DeviceScanner.ScanAsync(Adb, _s);
            int nc = DeviceScanner.LastConnectedCount, nm = DeviceScanner.LastMdnsCount;
            SetStep(0, nc > 0 ? Step.Ok : Step.Idle, nc > 0 ? $"{nc} povezano" : "nijedan");
            SetStep(1, nm > 0 ? Step.Ok : Step.Fail, nm > 0 ? $"{nm} na mreži" : "ništa (mreža ga blokira?)");

            // Zapamti (MAC, IP, port) svaki povezan telefon — po tome ga kasnije nalazimo bez mDNS-a
            foreach (var d in found.Where(d => d.State == "device" && d.Serial != null && !_remembered.Contains(d.Key)).ToList())
            {
                _remembered.Add(d.Key);
                await RememberPhoneAsync(d.Key, d.Name, d.Serial!);
            }
            foreach (var x in found) x.IsFavorite = x.Key == _s.FavoriteKey;

            // Poznat telefon nije vidljiv (mreža bez mDNS-a, nova IP adresa, novi port) → potraži ga.
            // Ranije se tražio samo omiljeni i samo uz "Automatski poveži" — zato često nije nalazio ništa.
            SeedKnownFromOldSettings();
            if (!ScrcpyRunning && _s.Known.Count > 0 && (_forceSearch || DateTime.UtcNow >= _nextNetSearch)
                && _s.Known.Keys.Any(k => !found.Any(d => d.Key == k && d.State is "device" or "available")))
            {
                _forceSearch = false;
                _nextNetSearch = DateTime.UtcNow.AddSeconds(30);
                bool hit = await FindKnownPhonesAsync(found);
                if (hit) found = await DeviceScanner.ScanAsync(Adb, _s);
            }

            UpdateList(found);

            Status(found.Count == 0
                ? "Nema telefona. Na telefonu uključi Wireless debugging (ista Wi-Fi mreža) ili ga poveži USB kablom."
                : $"Pronađeno telefona: {found.Count}. Dupli klik ili „Poveži“ za pokretanje.");

            if (!ScrcpyRunning && !_launching && _s.SavedTimeoutKey != null)
                await RestoreTimeoutAsync();

            if (ChkAutoConnect.IsChecked == true && !_autoLaunched && !_launching && _s.FavoriteKey != null
                && !ScrcpyRunning && DateTime.UtcNow >= _nextAutoTry)
            {
                var fav = _devices.FirstOrDefault(d => d.IsFavorite && d.State is "device" or "available");
                if (fav != null)
                {
                    _autoLaunched = true;
                    _scanning = false; // ConnectAndLaunch sam osvežava listu na kraju
                    await ConnectAndLaunchAsync(fav, auto: true);
                }
            }
        }
        catch (Exception ex)
        {
            Status("Greška: " + ex.Message);
        }
        finally
        {
            _scanning = false;
        }
    }

    static bool AdbOnPath() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(d => { try { return File.Exists(Path.Combine(d, "adb.exe")); } catch { return false; } });

    void UpdateList(List<DeviceInfo> found)
    {
        // Ne diraj listu ako se ništa nije promenilo (da selekcija ne skače)
        if (found.Select(d => d.Signature).SequenceEqual(_devices.Select(d => d.Signature))) return;

        var selKey = (DeviceList.SelectedItem as DeviceInfo)?.Key;
        _devices.Clear();
        foreach (var d in found) _devices.Add(d);

        DeviceList.SelectedItem =
            _devices.FirstOrDefault(d => d.Key == selKey)
            ?? _devices.FirstOrDefault(d => d.IsFavorite)
            ?? _devices.FirstOrDefault();
        UpdateHero();
    }

    // ---------- Povezivanje i pokretanje ----------

    bool ScrcpyRunning
    {
        get { try { return _scrcpy != null && !_scrcpy.HasExited; } catch { return false; } }
    }

    /// <summary>Povezuje telefon ako već nije povezan i vraća adb serial (ili null).</summary>
    async Task<string?> EnsureConnectedAsync(DeviceInfo d)
    {
        if (d.State == "unauthorized")
        {
            Status("Na telefonu potvrdi „Allow USB debugging“, pa pokušaj ponovo.");
            return null;
        }
        if (d.Serial != null && d.State == "device") return d.Serial;
        if (d.Address != null)
        {
            Status($"Povezujem {d.Name} ({d.Address})…");
            var r = await Proc.RunAsync(Adb, $"connect {d.Address}", 15000);
            if (r.Contains("connected to")) return d.Address;
            Status("Povezivanje nije uspelo: " + r.Trim() +
                   " — ako telefon nije uparen, klikni „Upari telefon…“.");
            return null;
        }
        Status($"Telefon nije spreman ({d.StatusText}).");
        return null;
    }

    static readonly Regex IpPort = new(@"^\d+\.\d+\.\d+\.\d+:\d+$");

    /// <summary>
    /// Proverava da telefon odgovara (adb get-state = device). Mrtvu IP vezu prvo obnovi, a ako ni to ne pomogne,
    /// potraži telefon ponovo (nova IP adresa ili port). Vraća serial koji radi, ili null.
    /// </summary>
    async Task<string?> ReadyAsync(DeviceInfo d, string serial)
    {
        for (int i = 0; i < 6; i++)
        {
            var st = (await Proc.RunAsync(Adb, $"-s {serial} get-state", 4000)).Trim();
            if (st == "device") return serial;
            Log.Write($"{serial}: stanje „{st}“ (pokušaj {i + 1})");
            if (i == 1 && IpPort.IsMatch(serial))
            {
                Status($"Obnavljam vezu sa „{d.Name}“…");
                await Proc.RunAsync(Adb, $"disconnect {serial}", 4000);
                await Proc.RunAsync(Adb, $"connect {serial}", 8000);
            }
            await Task.Delay(700);
        }

        // Stara adresa ne radi → traži telefon iznova (MAC → IP → port)
        if (!d.IsUsb && _s.Known.TryGetValue(d.Key, out var kp))
        {
            Status($"„{d.Name}“ ne odgovara na {serial} — tražim ga ponovo…");
            await Proc.RunAsync(Adb, $"disconnect {serial}", 4000);
            kp.LastPort = 0; // stari port je mrtav — ne pokušavaj ga prvog
            var others = (await DeviceScanner.ScanAsync(Adb, _s)).Where(x => x.Key != d.Key).ToList();
            if (await FindKnownPhonesAsync(others) && kp.LastIp != null && kp.LastPort > 0)
            {
                var fresh = $"{kp.LastIp}:{kp.LastPort}";
                var st = (await Proc.RunAsync(Adb, $"-s {fresh} get-state", 4000)).Trim();
                if (st == "device") return fresh;
            }
        }
        Status($"„{d.Name}“ ne odgovara. Da li je telefon na Wi-Fi-ju i da li je Wireless debugging uključen?");
        return null;
    }

    async Task ConnectAndLaunchAsync(DeviceInfo d, bool auto = false)
    {
        if (_launching) return;
        if (_scrcpyDir == null)
        {
            MessageBox.Show(this, "scrcpy.exe nije pronađen. Izaberi folder scrcpy-ja.", "ScrcpyZ",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (ScrcpyRunning)
        {
            if (_currentKey == d.Key)
            {
                _scrcpy!.Refresh();
                await ScrcpyKeys.BringToFrontAsync(_scrcpy.MainWindowHandle);
                Status("scrcpy je već pokrenut za ovaj telefon.");
                return;
            }
            if (MessageBox.Show(this, "scrcpy već radi za drugi telefon. Zatvoriti ga i povezati ovaj?", "ScrcpyZ",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { _scrcpy!.Kill(true); _scrcpy.WaitForExit(3000); } catch { }
        }

        _launching = true;
        _autoLaunched = true; // ručno pokretanje: automatsko više ne treba
        bool started = false;
        SaveOptions();
        BtnConnect.IsEnabled = false;
        try
        {
            var serial = await EnsureConnectedAsync(d);
            if (serial == null) return;

            // Telefon mora stvarno da odgovara: adb ume da drži mrtvu vezu (stara IP/port) kao "povezan",
            // pa je scrcpy padao sa "state=offline".
            serial = await ReadyAsync(d, serial);
            if (serial == null) return;

            if (_s.AutoUnlock)
            {
                Status("Otključavam telefon…");
                Status(await Phone.UnlockAsync(Adb, serial, _s));
            }

            // Vreme gašenja ekrana sada menja sam scrcpy (--screen-off-timeout) i vraća staro pri izlasku,
            // čak i kad veza pukne. Ranije je ScrcpyZ to radio sam i ponekad "zapamtio" pogrešnu vrednost.

            started = Launch(serial, d.Name, d.Key);
        }
        finally
        {
            _launching = false;
            UpdateHero();
            if (auto && !started)
            {
                // automatsko povezivanje nije uspelo — probaj ponovo za 20 s (ranije je odustajao zauvek)
                _autoLaunched = false;
                _nextAutoTry = DateTime.UtcNow.AddSeconds(20);
            }
        }
        await RefreshAsync();
    }

    // ---------- Poznati telefoni: nalaženje po MAC adresi ----------

    /// <summary>Iz starih podešavanja (omiljeni + poslednja adresa) napravi prvi "poznat telefon".</summary>
    void SeedKnownFromOldSettings()
    {
        if (_s.FavoriteKey == null || DeviceScanner.IsIpKey(_s.FavoriteKey) || _s.Known.ContainsKey(_s.FavoriteKey)) return;
        var kp = new KnownPhone { Name = _s.Names.GetValueOrDefault(_s.FavoriteKey) };
        var m = Regex.Match(_s.LastAddress ?? "", @"^(\d+\.\d+\.\d+\.\d+):(\d+)$");
        if (m.Success) { kp.LastIp = m.Groups[1].Value; kp.LastPort = int.Parse(m.Groups[2].Value); }
        _s.Known[_s.FavoriteKey] = kp;
        _s.Save();
    }

    async Task RememberPhoneAsync(string key, string name, string serial)
    {
        if (DeviceScanner.IsIpKey(key)) return;
        try
        {
            var ipm = Regex.Match(serial, @"^(\d+\.\d+\.\d+\.\d+):(\d+)$");
            string? ip = ipm.Success ? ipm.Groups[1].Value : await Phone.WifiIpAsync(Adb, serial);
            if (ip == null) return;
            var kp = _s.Known.GetValueOrDefault(key) ?? new KnownPhone();
            kp.Name = name;
            kp.LastIp = ip;
            if (ipm.Success) kp.LastPort = int.Parse(ipm.Groups[2].Value);
            var mac = await MacFinder.MacOfAsync(ip);
            if (mac != null) kp.Mac = mac;
            _s.Known[key] = kp;
            // Prvi telefon sa kojim se ScrcpyZ poveže postaje omiljeni (ranije je zvezdica morala ručno,
            // pa se telefon nikad nije povezivao sam)
            if (_s.FavoriteKey == null)
            {
                _s.FavoriteKey = key;
                Log.Write($"„{name}“ je postao omiljeni telefon (prvi povezani).");
                _devices.Clear(); // osveži zvezdicu
            }
            _s.Save();
            Log.Write($"Zapamćen telefon {name} ({key}): IP {ip}, port {(kp.LastPort > 0 ? kp.LastPort : "?")}, MAC {kp.Mac ?? "?"}");
        }
        catch (Exception ex) { Log.Write("Pamćenje telefona nije uspelo: " + ex.Message); }
    }

    /// <summary>
    /// Traži poznate telefone koji nisu u listi: MAC → IP (ARP tabela), pa na toj IP adresi
    /// poslednji port, 5555 i na kraju ceo opseg portova Wireless debugginga.
    /// </summary>
    async Task<bool> FindKnownPhonesAsync(List<DeviceInfo> found)
    {
        bool any = false, swept = false;
        Dictionary<string, string>? arp = null;
        var started = DateTime.Now;
        SetStep(2, Step.Run, "tražim…");
        SetStep(3, Step.Idle, "");

        foreach (var (key, kp) in _s.Known.ToList())
        {
            if (found.Any(d => d.Key == key && d.State is "device" or "available")) continue;
            string name = kp.Name ?? key;
            string? ip = null;

            if (kp.Mac != null)
            {
                arp ??= await MacFinder.ReadArpAsync();
                if (!arp.TryGetValue(kp.Mac, out ip) && !swept)
                {
                    Status($"Tražim „{name}“ na mreži…");
                    await MacFinder.PingSweepAsync();
                    swept = true;
                    arp = await MacFinder.ReadArpAsync();
                    arp.TryGetValue(kp.Mac, out ip);
                }
            }
            ip ??= kp.LastIp;
            Log.Write($"Traženje „{name}“: MAC {kp.Mac ?? "?"} → IP {ip ?? "nije pronađena"}");
            if (ip == null || !IPAddress.TryParse(ip, out var addr))
            {
                SetStep(2, Step.Fail, kp.Mac == null ? "MAC još nije poznat" : "nije na mreži");
                continue;
            }
            SetStep(2, Step.Ok, ip);
            SetStep(3, Step.Run, "tražim port…");

            // 1) brzo: poslednji port i 5555; 2) ako ništa od toga nije adb ovog telefona → ceo opseg portova
            var tried = new HashSet<int>();
            var quick = new List<int>();
            foreach (var p in new[] { kp.LastPort, NetFinder.Port }.Where(p => p > 0).Distinct())
                if (await NetFinder.PortOpenAsync(addr, p, 700)) quick.Add(p);

            int? hitPort = await TryPortsAsync(ip, quick, key, tried);
            if (hitPort == null)
            {
                Status($"Tražim port Wireless debugginga na {ip}…");
                var all = await MacFinder.OpenPortsAsync(addr);
                Log.Write($"Otvoreni portovi na {ip}: {(all.Count == 0 ? "nijedan" : string.Join(", ", all))}");
                hitPort = await TryPortsAsync(ip, all.Where(x => !tried.Contains(x)).Take(6).ToList(), key, tried);
            }

            if (hitPort is int hp)
            {
                SetStep(3, Step.Ok, hp.ToString());
                kp.LastIp = ip; kp.LastPort = hp; _s.Save();
                Status($"„{name}“ pronađen na {ip}:{hp}.");
                any = true;
            }
            else
            {
                SetStep(3, Step.Fail, tried.Count == 0 ? "nijedan otvoren" : "nije adb");
                Status($"„{name}“ nije pronađen. Da li je na Wi-Fi-ju i da li je Wireless debugging uključen?");
            }
        }
        SearchInfo.Text = $"poslednja pretraga {started:HH:mm} · {(int)(DateTime.Now - started).TotalSeconds} s";
        return any;
    }

    /// <summary>Pokušava adb connect na date portove; vraća port na kom je telefon sa tim serijskim brojem.</summary>
    async Task<int?> TryPortsAsync(string ip, List<int> ports, string key, HashSet<int> tried)
    {
        foreach (var p in ports)
        {
            tried.Add(p);
            var target = $"{ip}:{p}";
            var r = await Proc.RunAsync(Adb, $"connect {target}", 6000);
            Log.Write($"adb connect {target}: {r.Trim()}");
            if (!r.Contains("connected to")) continue;

            string? sn = null;
            for (int i = 0; i < 3 && sn == null; i++)
            {
                await Task.Delay(600);
                sn = await Phone.SerialNoAsync(Adb, target);
            }
            if (sn == key) return p;
            // tuđi uređaj ili mrtva/neodobrena veza (npr. stari port 5555) — prekini je
            if (sn == null || !r.Contains("already")) await Proc.RunAsync(Adb, $"disconnect {target}", 5000);
        }
        return null;
    }

    async void BtnAddress_Click(object sender, RoutedEventArgs e)
    {
        var w = new AddressWindow(_s.LastAddress?.Split(':')[0] ?? "") { Owner = this };
        if (w.ShowDialog() != true) return;

        Status($"Povezujem {w.Address}…");
        var r = await Proc.RunAsync(Adb, $"connect {w.Address}", 15000);
        if (!r.Contains("connected to"))
        {
            Status("Povezivanje nije uspelo: " + r.Trim());
            return;
        }
        _s.LastAddress = w.Address; _s.Save();
        _nextAutoTry = DateTime.MinValue;
        await Task.Delay(800);
        await RefreshAsync();
        Status($"Povezan na {w.Address}. Klikni „Poveži“.");
    }

    /// <summary>
    /// --stay-awake radi samo kad je telefon na punjaču/USB-u. Preko Wi-Fi-ja privremeno
    /// produžimo vreme gašenja ekrana, a staru vrednost vraćamo kad se scrcpy zatvori.
    /// </summary>
    async Task KeepAwakeAsync(string serial, string key)
    {
        var current = await Phone.GetScreenTimeoutAsync(Adb, serial);
        if (current == null) return;
        if (current != Phone.KeepAwakeTimeout)
        {
            _s.SavedTimeoutKey = key;
            _s.SavedTimeoutValue = current;
            _s.Save();
        }
        await Phone.SetScreenTimeoutAsync(Adb, serial, Phone.KeepAwakeTimeout);
    }

    async Task RestoreTimeoutAsync(string? serial = null)
    {
        if (_s.SavedTimeoutKey == null || _s.SavedTimeoutValue == null) return;
        // Stare verzije su ponekad zapamtile već produženo vreme (10 min i više) kao "originalno" — to ne vraćaj.
        if (!long.TryParse(_s.SavedTimeoutValue, out var ms) || ms >= 600_000)
        {
            _s.SavedTimeoutKey = null; _s.SavedTimeoutValue = null; _s.Save();
            return;
        }
        serial ??= _devices.FirstOrDefault(d => d.Key == _s.SavedTimeoutKey && d.State == "device")?.Serial;
        if (serial == null) return; // telefon trenutno nije povezan — vratiće se kasnije
        await Phone.SetScreenTimeoutAsync(Adb, serial, _s.SavedTimeoutValue);
        // obriši sačuvanu vrednost tek kad se potvrdi da je vraćena (posle prekida veze komanda ne prolazi)
        if (await Phone.GetScreenTimeoutAsync(Adb, serial) != _s.SavedTimeoutValue) return;
        _s.SavedTimeoutKey = null;
        _s.SavedTimeoutValue = null;
        _s.Save();
    }

    bool Launch(string serial, string name, string key)
    {
        var psi = new ProcessStartInfo(Path.Combine(_scrcpyDir!, "scrcpy.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _scrcpyDir!,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["ADB"] = Adb;
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("--window-title=" + name);
        foreach (var a in BuildArgs()) psi.ArgumentList.Add(a);

        var log = new StringBuilder();
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        DataReceivedEventHandler collect = (_, e) =>
        {
            if (e.Data != null) lock (log) log.AppendLine(e.Data);
        };
        p.OutputDataReceived += collect;
        p.ErrorDataReceived += collect;
        p.Exited += (_, _) => Dispatcher.BeginInvoke(async () =>
        {
            if (_scrcpy == p && !IsVisible) ShowFromTray(); // scrcpy zatvoren → vrati ScrcpyZ
            if (_s.SavedTimeoutKey == key) await RestoreTimeoutAsync(serial);
            int code;
            try { code = p.ExitCode; } catch { code = 0; }
            if (code == 1)
            {
                string text;
                lock (log) text = string.Join(Environment.NewLine,
                    log.ToString().Split(Environment.NewLine).TakeLast(15));
                Log.Write("scrcpy greška: " + text.Replace(Environment.NewLine, " | "));
                bool deadLink = text.Contains("offline") || text.Contains("could not be connected")
                                || text.Contains("not found");
                if (deadLink && _scrcpy == p && DateTime.UtcNow - _lastRetry > TimeSpan.FromMinutes(1))
                {
                    _lastRetry = DateTime.UtcNow;
                    Status($"Veza sa „{name}“ nije radila — povezujem ponovo…");
                    await Proc.RunAsync(Adb, $"disconnect {serial}", 4000);
                    _forceSearch = true;
                    await RefreshAsync();
                    var again = _devices.FirstOrDefault(x => x.Key == key);
                    if (again != null) { await ConnectAndLaunchAsync(again); return; }
                }
                MessageBox.Show(this, "scrcpy se zatvorio sa greškom:\n\n" + text, "ScrcpyZ",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                Status("scrcpy se zatvorio sa greškom.");
            }
            else if (code == 2)
            {
                Status($"Veza sa telefonom „{name}“ je prekinuta.");
                // veza pukla (nova IP, telefon van dometa) — kad se telefon ponovo pojavi, poveži ga sam
                if (_scrcpy == p) { _autoLaunched = false; _nextAutoTry = DateTime.UtcNow.AddSeconds(5); }
            }
            else
                Status("scrcpy je zatvoren.");
        });

        try
        {
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _scrcpy = p;
            _currentSerial = serial;
            _currentKey = key;
            Status($"scrcpy pokrenut za „{name}“ ({serial}).");
            if (_s.ScreenOff) _ = ScreenOffAfterStartAsync(p);
            if (_s.TrayAfterConnect) _ = TrayAfterStartAsync(p, name);
            return true;
        }
        catch (Exception ex)
        {
            Status("Ne mogu da pokrenem scrcpy: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// --turn-screen-off ne radi ako se ekran kasnije probudi, pa po pokretanju
    /// sačekamo prozor scrcpy-ja i pošaljemo mu Alt+O.
    /// </summary>
    async Task ScreenOffAfterStartAsync(Process p)
    {
        var hwnd = await ScrcpyKeys.WaitForWindowAsync(p);
        if (hwnd == IntPtr.Zero) return;
        await Task.Delay(1500); // da se prikaz stabilizuje
        for (int i = 0; i < 3 && !p.HasExited; i++)
        {
            if (await ScrcpyKeys.SendAltOAsync(hwnd)) return;
            await Task.Delay(1000);
        }
    }

    /// <summary>Kad se pojavi prozor scrcpy-ja, sakrij ScrcpyZ u tray.</summary>
    async Task TrayAfterStartAsync(Process p, string name)
    {
        var hwnd = await ScrcpyKeys.WaitForWindowAsync(p);
        if (hwnd == IntPtr.Zero || _scrcpy != p || !ScrcpyRunning) return;
        HideToTray(name);
    }

    // ---------- Tray ----------

    void HideToTray(string? phone = null)
    {
        _tray ??= CreateTray();
        phone ??= _devices.FirstOrDefault(d => d.Key == _currentKey)?.Name;
        _tray.Show(phone != null ? $"ScrcpyZ — {phone}" : "ScrcpyZ");
        Hide();
    }

    void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _tray?.Remove();
    }

    TrayIcon CreateTray()
    {
        var t = new TrayIcon();
        t.Activate += ShowFromTray;

        t.Items.Add(new TrayMenuItem("Otvori ScrcpyZ", ShowFromTray, IsDefault: true));
        t.Items.Add(new TrayMenuItem("Prikaži scrcpy prozor", async () =>
        {
            if (!ScrcpyRunning || _scrcpy == null) return;
            _scrcpy.Refresh();
            await ScrcpyKeys.BringToFrontAsync(_scrcpy.MainWindowHandle);
        }));
        t.Items.Add(TrayMenuItem.Separator);
        t.Items.Add(new TrayMenuItem("Otključaj telefon", () => BtnUnlock_Click(this, new RoutedEventArgs())));
        t.Items.Add(new TrayMenuItem("Ugasi ekran telefona", () => BtnScreenOff_Click(this, new RoutedEventArgs())));
        t.Items.Add(TrayMenuItem.Separator);
        t.Items.Add(new TrayMenuItem("Zatvori ScrcpyZ", Close));
        return t;
    }

    List<string> BuildArgs()
    {
        var a = new List<string>();
        if (_s.ScreenOff) a.Add("--turn-screen-off");
        if (_s.StayAwake)
        {
            a.Add("--stay-awake");                       // radi samo dok je telefon na punjaču/USB-u
            if (!_s.Extra.Contains("--screen-off-timeout"))
                a.Add("--screen-off-timeout=1800");      // 30 min dok scrcpy radi; scrcpy vraća staro pri izlasku
        }
        if (_s.NoAudio) a.Add("--no-audio");
        if (_s.OnTop) a.Add("--always-on-top");
        if (_s.Fullscreen) a.Add("--fullscreen");
        if (_s.MaxSize > 0) a.Add($"--max-size={_s.MaxSize}");
        if (_s.Bitrate > 0) a.Add($"--video-bit-rate={_s.Bitrate}M");
        a.AddRange(Regex.Matches(_s.Extra, "\"([^\"]*)\"|(\\S+)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
        return a;
    }

    // ---------- Dugmad ----------

    async void BtnConnect_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is DeviceInfo d) await ConnectAndLaunchAsync(d);
        else Status("Izaberi telefon iz liste.");
    }

    async void DeviceList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DeviceList.SelectedItem is DeviceInfo d) await ConnectAndLaunchAsync(d);
    }

    async void BtnUnlock_Click(object sender, RoutedEventArgs e)
    {
        SaveOptions();
        var serial = await SelectedSerialAsync();
        if (serial == null) { if (DeviceList.SelectedItem == null) Status("Izaberi telefon iz liste."); return; }

        Status("Otključavam telefon…");
        Status(await Phone.UnlockAsync(Adb, serial, _s));
    }

    async void BtnScreenOff_Click(object sender, RoutedEventArgs e)
    {
        if (!ScrcpyRunning || _scrcpy == null)
        {
            Status("scrcpy nije pokrenut — prvo klikni „Poveži“.");
            return;
        }
        _scrcpy.Refresh();
        if (await ScrcpyKeys.SendAltOAsync(_scrcpy.MainWindowHandle))
            Status("Ekran telefona je ugašen (prikaz u scrcpy-ju ostaje). Alt+Shift+O ga pali.");
        else
            Status("Prozor scrcpy-ja nije mogao da dobije fokus — klikni na njega i pritisni Alt+O.");
    }

    async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        _forceSearch = true;
        await RefreshAsync();
    }

    void BtnLog_Click(object sender, RoutedEventArgs e)
    {
        Log.Write("— dnevnik otvoren —");
        try { Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); }
        catch (Exception ex) { Status("Ne mogu da otvorim dnevnik: " + ex.Message); }
    }

    async void BtnFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceInfo d) { Status("Izaberi telefon iz liste."); return; }
        if (_s.FavoriteKey != d.Key && DeviceScanner.IsIpKey(d.Key))
        {
            // ključ bi bio IP adresa, koja se menja → omiljeni ne bi radio posle nove adrese
            Status("Serijski broj telefona još nije poznat. Klikni „Poveži“, pa ponovo „★ Omiljeni“.");
            return;
        }
        _s.FavoriteKey = _s.FavoriteKey == d.Key ? null : d.Key;
        _s.Save();
        Status(_s.FavoriteKey == null ? "Omiljeni telefon uklonjen." : $"„{d.Name}“ je omiljeni telefon.");
        _devices.Clear(); // prisilno osvežavanje zvezdice
        await RefreshAsync();
    }

    async void BtnPair_Click(object sender, RoutedEventArgs e)
    {
        var w = new PairWindow(Adb) { Owner = this };
        if (w.ShowDialog() == true) await RefreshAsync();
    }

    async void BtnFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Izaberi folder u kom je scrcpy.exe" };
        if (_scrcpyDir != null) dlg.InitialDirectory = _scrcpyDir;
        if (dlg.ShowDialog(this) != true) return;

        if (!File.Exists(Path.Combine(dlg.FolderName, "scrcpy.exe")))
        {
            MessageBox.Show(this, "U tom folderu nema scrcpy.exe.", "ScrcpyZ",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _s.ScrcpyFolder = dlg.FolderName;
        _s.Save();
        LocateScrcpy();
        await RefreshAsync();
    }
}

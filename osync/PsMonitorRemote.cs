using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Spectre.Console;

namespace osync;

/// <summary>Graph shown by psmonitor for a remote server (I cycles).</summary>
public enum RemoteGraphMode
{
    Vram,      // memory the loaded models hold in VRAM
    Ram,       // memory the loaded models hold outside VRAM
    Tokens,    // generation speed (xOllama)
    Slots,     // busy slots (xOllama)
    GpuUtil,   // the selected GPU's utilization (xOllama system telemetry, as are the modes below)
    GpuPower,
    GpuTemp,
    GpuVram,   // the selected GPU's memory in use
    GpuClock,
    GpuFan,
    HostCpu,   // the whole host's CPU
    HostMem,
    ServerCpu, // the server's process tree, of one core
    ServerMem, // the server's process tree, resident memory
    KvHost     // host RAM held by the KV rolling window of the loaded models (xOllama, kv_host_telemetry_v1)
}

/// <summary>
/// psmonitor's view, the same for every server: what the server's API reports (see <see cref="RemoteServerMonitor"/>).
/// For a server on another machine that is all there is: nothing is read from this machine. For a server on this
/// machine that sends no system telemetry (stock Ollama, an older xOllama), the System panel and the GPUs are read
/// here instead (<see cref="LocalReadings"/>).
/// </summary>
public partial class PsMonitorUI
{
    private readonly bool _remote;
    private RemoteSnapshot? _remoteData;
    private RemoteGraphMode? _secondGraphMode = RemoteGraphMode.ServerCpu;  // the graph under the main one (O cycles), when there is room
    private string _gpuDriverInfo = "";
    private readonly RateAverage _tpsAverage = new(TimeSpan.FromSeconds(30));
    private RemoteGraphMode _remoteGraphMode = RemoteGraphMode.Vram;
    private int _remoteGpu;  // index into the telemetry devices, for the GPU graphs (G cycles)
    private volatile string? _selectedModel;  // the loaded model whose details show under the table (Up/Down, Esc)
    private volatile bool _selectedOnSecondary;  // the selected model is the secondary server's

    // The secondary server (second -d): its loaded models are listed in a table of their own under the first's
    private readonly string? _secondaryHost;
    private readonly RemoteServerMonitor? _secondaryMonitor;
    private RemoteSnapshot? _secondaryData;
    private List<RunningModel>? SecondaryModels => _secondaryData is { Connected: true } d ? d.Models : null;

    // A note in the status bar (unloading, unloaded, an error), shown for a few seconds
    private volatile string? _statusMessage;
    private DateTime _statusUntil;
    private volatile bool _collectNow;  // read the servers now rather than at the next refresh (after an unload)

    private string? StatusMessage => _statusMessage != null && DateTime.UtcNow < _statusUntil ? _statusMessage : null;

    private void ShowStatus(string message, int seconds = 6)
    {
        _statusUntil = DateTime.UtcNow.AddSeconds(seconds);
        _statusMessage = message;
        _needsRedraw = true;
    }

    /// <summary>Selects a loaded model (null: none) and has its details read now rather than at the next refresh.</summary>
    private void SelectModel(string? name, bool secondary = false)
    {
        _selectedModel = name;
        _selectedOnSecondary = name != null && secondary;
        // only the server the model is on reads its details
        var (on, off) = _selectedOnSecondary ? (_secondaryMonitor, _remoteMonitor) : (_remoteMonitor, _secondaryMonitor);
        off?.Select(null);
        on?.Select(name, () => _needsRedraw = true);
    }

    /// <summary>The models Up/Down moves through: the first server's, then the secondary's.</summary>
    private List<(bool Secondary, string Name)> SelectableModels()
    {
        var list = new List<(bool, string)>();
        if (_loadedModels is { } primary) list.AddRange(primary.Select(m => (false, m.Name ?? "")));
        if (SecondaryModels is { } secondary) list.AddRange(secondary.Select(m => (true, m.Name ?? "")));
        return list;
    }

    /// <summary>Up/Down: the previous or next loaded model; from no selection Down picks the first and Up the last.</summary>
    private void MoveSelection(int step)
    {
        var models = SelectableModels();
        if (models.Count == 0) { SelectModel(null); return; }
        var at = NextSelection(models, _selectedModel == null ? null : (_selectedOnSecondary, _selectedModel), step);
        SelectModel(models[at].Name, models[at].Secondary);
    }

    /// <summary>The index Up/Down moves to in <paramref name="names"/>; stays at either end.</summary>
    internal static int NextSelection(IReadOnlyList<string> names, string? selected, int step) =>
        NextSelection(names.Select(n => (false, n)).ToList(), selected == null ? null : (false, selected), step);

    /// <summary>The index Up/Down moves to in <paramref name="models"/> (server, name); stays at either end.</summary>
    internal static int NextSelection(IReadOnlyList<(bool Secondary, string Name)> models, (bool Secondary, string Name)? selected, int step)
    {
        var at = selected is not { } sel ? -1 : models.ToList().FindIndex(m =>
            m.Secondary == sel.Secondary && string.Equals(m.Name, sel.Name, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return step > 0 ? 0 : models.Count - 1;
        return Math.Clamp(at + step, 0, models.Count - 1);
    }

    // U asks first: the model and server waiting for y (any other key cancels)
    private (string Name, RemoteServerMonitor Monitor, string Host)? _pendingUnload;

    /// <summary>U: asks whether to unload the selected model on the server it is loaded on (y/N).</summary>
    private void UnloadSelected()
    {
        var name = _selectedModel;
        var monitor = _selectedOnSecondary ? _secondaryMonitor : _remoteMonitor;
        if (name == null || monitor == null)
        {
            ShowStatus("Select a model with Up/Down first, then U unloads it");
            return;
        }
        var host = _selectedOnSecondary ? _secondaryHost! : _ollamaHost;
        _pendingUnload = (name, monitor, host);
        ShowStatus($"Unload {name} from {host}? y/N", 3600);
    }

    /// <summary>
    /// The key after U: y unloads the model, in the background; any other key cancels (and does nothing else).
    /// Returns false when no unload was waiting for an answer.
    /// </summary>
    private bool AnswerUnload(ConsoleKeyInfo key)
    {
        if (_pendingUnload is not { } pending) return false;
        _pendingUnload = null;
        if (key.Key != ConsoleKey.Y)
        {
            ShowStatus($"Unload of {pending.Name} cancelled", 3);
            return true;
        }
        ShowStatus($"Unloading {pending.Name}...", 60);
        _ = Task.Run(async () =>
        {
            var error = await pending.Monitor.UnloadAsync(pending.Name);
            ShowStatus(error == null ? $"Unloaded {pending.Name}" : $"Could not unload {pending.Name}: {error}");
            _collectNow = true;
        });
        return true;
    }

    /// <summary>The selected model's details, from the last snapshot; null when nothing is selected or it was unloaded.</summary>
    private ModelDetail? SelectedDetail()
    {
        var name = _selectedModel;
        var secondary = _selectedOnSecondary;
        var data = secondary ? _secondaryData : _remoteData;
        var models = secondary ? SecondaryModels : _loadedModels;
        if (name == null || data == null || models == null) return null;
        var model = models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (model == null) return null;
        data.Engine.TryGetValue(name, out var stats);
        data.Placements.TryGetValue(name, out var placement);
        return ModelDetail.Build(model, stats?.Engine ?? "", placement, stats?.Props, stats?.Kv, stats?.Slots, data.SelectedShow);
    }

    /// <summary>A model's memory in and outside VRAM: the OS's measurement when the engine reports one, else the server's figures.</summary>
    private MemorySplit ModelMemory(RunningModel model) => ModelMemory(model, _remoteData);

    private static MemorySplit ModelMemory(RunningModel model, RemoteSnapshot? data)
    {
        RemoteEngineStats? stats = null;
        RemoteModelPlacement? placement = null;
        data?.Engine.TryGetValue(model.Name ?? "", out stats);
        data?.Placements.TryGetValue(model.Name ?? "", out placement);
        return MemorySplit.FromProcess(stats?.Process, model.Size, model.SizeVram) ?? MemorySplit.From(model.Size, model.SizeVram, placement?.KvHostBytes);
    }

    private void InitRemoteGraphs()
    {
        foreach (var key in new[] { "r_vram", "r_ram", "r_tps", "r_slots", "r_scpu", "r_smem", "r_kvhost" })
            _graphs[key] = new BrailleGraph(MaxStoredDataPoints / 2, _currentGraphHeight, 0, 100, autoScale: true);
        foreach (var key in new[] { "r_hcpu", "r_hmem" })
            _graphs[key] = new BrailleGraph(MaxStoredDataPoints / 2, _currentGraphHeight, 0, 100);
    }

    private static string GpuGraphKey(RemoteDevice device, RemoteGraphMode mode) => $"r_gpu_{mode}_{device.PciId}_{device.Name}";

    private BrailleGraph GpuGraph(RemoteDevice device, RemoteGraphMode mode)
    {
        var key = GpuGraphKey(device, mode);
        if (!_graphs.TryGetValue(key, out var graph))
            _graphs[key] = graph = mode is RemoteGraphMode.GpuUtil or RemoteGraphMode.GpuVram or RemoteGraphMode.GpuFan
                ? new BrailleGraph(MaxStoredDataPoints / 2, _currentGraphHeight, 0, 100)
                : new BrailleGraph(MaxStoredDataPoints / 2, _currentGraphHeight, 0, 100, autoScale: true);
        return graph;
    }

    /// <summary>The GPUs the server sends live readings for (system telemetry), in its order.</summary>
    private List<RemoteDevice> TelemetryDevices =>
        _remoteData?.System?.Devices.Where(d => d.Telemetry != null).ToList() ?? new List<RemoteDevice>();

    private RemoteDevice? SelectedRemoteGpu
    {
        get
        {
            var devices = TelemetryDevices;
            return devices.Count == 0 ? null : devices[Math.Clamp(_remoteGpu, 0, devices.Count - 1)];
        }
    }

    private void CycleRemoteGpu()
    {
        var count = TelemetryDevices.Count;
        _remoteGpu = count == 0 ? 0 : (_remoteGpu + 1) % count;
    }

    private bool RemoteIsXOllama => _remoteData?.Flavor == ServerFlavor.XOllama;

    /// <summary>The graphs this server has data for: GPU, host and server graphs only with system telemetry.</summary>
    private List<RemoteGraphMode> RemoteGraphModes()
    {
        var modes = new List<RemoteGraphMode> { RemoteGraphMode.Vram, RemoteGraphMode.Ram };
        if (RemoteIsXOllama)
            modes.AddRange(new[] { RemoteGraphMode.Tokens, RemoteGraphMode.Slots });
        if (_remoteData?.KvHostBytes is { Count: > 0 })
            modes.Add(RemoteGraphMode.KvHost);
        if (TelemetryDevices.Count > 0)
        {
            modes.AddRange(new[] { RemoteGraphMode.GpuUtil, RemoteGraphMode.GpuPower, RemoteGraphMode.GpuTemp, RemoteGraphMode.GpuVram });
            // only the readings some GPU has
            if (TelemetryDevices.Any(d => d.Telemetry!.ClockMhz != null)) modes.Add(RemoteGraphMode.GpuClock);
            if (TelemetryDevices.Any(d => d.Telemetry!.FanPct != null)) modes.Add(RemoteGraphMode.GpuFan);
        }
        if (_remoteData?.System?.Host != null)
            modes.AddRange(new[] { RemoteGraphMode.HostCpu, RemoteGraphMode.HostMem });
        if (_remoteData?.System?.Server != null)
            modes.AddRange(new[] { RemoteGraphMode.ServerCpu, RemoteGraphMode.ServerMem });
        return modes;
    }

    private void CycleRemoteGraph()
    {
        var modes = RemoteGraphModes();
        var at = modes.IndexOf(_remoteGraphMode);
        _remoteGraphMode = modes[(at + 1) % modes.Count];
    }

    /// <summary>O: the second graph shows the server's CPU, then its memory, then nothing.</summary>
    private void CycleSecondGraph() => _secondGraphMode = _secondGraphMode switch
    {
        RemoteGraphMode.ServerCpu => RemoteGraphMode.ServerMem,
        RemoteGraphMode.ServerMem => null,
        _ => RemoteGraphMode.ServerCpu
    };

    private async Task CollectServerDataAsync()
    {
        try
        {
            var secondaryTask = _secondaryMonitor?.CollectAsync();
            var snapshot = await _remoteMonitor.CollectAsync();
            if (secondaryTask != null)
            {
                try { _secondaryData = await secondaryTask; }
                catch { _secondaryData = new RemoteSnapshot { Connected = false }; }
            }
            // A server on this machine without system telemetry: this machine's readings take its place
            if (!_remote && snapshot.System == null)
                snapshot = await WithLocalReadingsAsync(snapshot);
            _remoteData = snapshot;
            _ollamaConnected = snapshot.Connected;
            _ollamaVersion = snapshot.Version;
            _loadedModels = snapshot.Connected ? snapshot.Models : null;
            // A selected model that was unloaded closes its box
            if (_selectedModel is { } sel &&
                (_selectedOnSecondary ? SecondaryModels : _loadedModels)?.Any(m => string.Equals(m.Name, sel, StringComparison.OrdinalIgnoreCase)) != true)
                SelectModel(null);

            if (snapshot.Connected)
            {
                const double GiB = 1024.0 * 1024 * 1024;
                var split = snapshot.Models.Select(ModelMemory).ToList();
                _graphs["r_vram"].AddDataPoint(split.Sum(m => m.Vram) / GiB, "green");
                _graphs["r_ram"].AddDataPoint(split.Sum(m => m.Ram) / GiB, "yellow");
                var tokensPerSecond = snapshot.Engine.Values.Sum(e => e.TokensPerSecond ?? 0);
                _graphs["r_tps"].AddDataPoint(tokensPerSecond, "aqua");
                _tpsAverage.Add(DateTime.UtcNow, tokensPerSecond);
                _graphs["r_slots"].AddDataPoint(snapshot.Engine.Values.Sum(e => e.SlotsBusy ?? 0), "orange1");
                // Only the models whose engine reports its window: an unknown is never drawn as 0
                if (snapshot.KvHostBytes is { Count: > 0 } kv)
                    _graphs["r_kvhost"].AddDataPoint(kv.Values.Sum(b => (double)b) / GiB, "fuchsia");
            }

            // Telemetry: a reading the server did not have (null) adds no point, it is never drawn as 0
            if (snapshot.System is { } system)
            {
                foreach (var d in system.Devices.Where(d => d.Telemetry != null))
                {
                    var t = d.Telemetry!;
                    if (t.UtilPct is { } util) GpuGraph(d, RemoteGraphMode.GpuUtil).AddDataPoint(util);
                    if (t.PowerW is { } power) GpuGraph(d, RemoteGraphMode.GpuPower).AddDataPoint(power, "orange1");
                    if (t.TempC is { } temp) GpuGraph(d, RemoteGraphMode.GpuTemp).AddDataPoint(temp, temp < 70 ? "green" : temp < 85 ? "yellow" : "red");
                    if (d.TotalMemory is > 0 && d.UsedMemory is { } used) GpuGraph(d, RemoteGraphMode.GpuVram).AddDataPoint(used * 100.0 / d.TotalMemory.Value);
                    if (t.ClockMhz is { } clock) GpuGraph(d, RemoteGraphMode.GpuClock).AddDataPoint(clock, "aqua");
                    if (t.FanPct is { } fan) GpuGraph(d, RemoteGraphMode.GpuFan).AddDataPoint(fan);
                }
                if (system.Host?.CpuPct is { } cpu) _graphs["r_hcpu"].AddDataPoint(cpu);
                if (system.Host is { MemTotal: > 0 } host && host.MemUsed is { } memUsed)
                    _graphs["r_hmem"].AddDataPoint(memUsed * 100.0 / host.MemTotal.Value);
                if (system.Server?.CpuPct is { } scpu) _graphs["r_scpu"].AddDataPoint(scpu, "aqua");
                if (system.Server?.Rss is { } rss) _graphs["r_smem"].AddDataPoint(rss / GiBf, "dodgerblue1");
            }
        }
        catch { }
    }

    /// <summary>The snapshot with this machine's CPU, memory, server processes and GPUs in place of the server's telemetry.</summary>
    private async Task<RemoteSnapshot> WithLocalReadingsAsync(RemoteSnapshot snapshot)
    {
        _gpuMonitor ??= new GpuMonitor();
        var gpus = await _gpuMonitor.CollectMetricsAsync();
        var system = _systemMetrics != null ? await _systemMetrics.GetSystemMetricsAsync() : null;
        var server = _systemMetrics?.GetOllamaMetrics();
        if (_gpuMonitor.HasGpu && _gpuDriverInfo.Length == 0 && _gpuMonitor.DriverVersion.Length > 0)
        {
            _gpuDriverInfo = $"{_gpuMonitor.GetSmiToolName()} driver {_gpuMonitor.DriverVersion}" +
                             (_gpuMonitor.SdkVersion.Length > 0 ? $" · {_gpuMonitor.GetSdkName()} {_gpuMonitor.SdkVersion}" : "");
        }

        var local = LocalReadings.Build(system, server, gpus, snapshot.Devices, Environment.ProcessorCount,
            Environment.MachineName, Environment.TickCount64 / 1000);
        return snapshot with { System = local, Devices = local.Devices, DevicesAsOf = local.AsOf, LocalReadings = true };
    }

    private void RenderFrame(int width, int height)
    {
        try
        {
            var devices = _remoteData?.Devices;
            var deviceRows = devices is { Count: > 0 } ? devices.Count : 0;
            var modelRows = Math.Max(1, _loadedModels?.Count ?? 1);
            var system = _remoteData?.System;
            var systemRows = system == null ? 0 : (system.Host != null ? 1 : 0) + (system.Server != null ? 1 : 0);
            // System panel (2 + rows), devices table (4 + rows, when any), graph panels (graph + 3 each), models table
            // (2 title lines + 4 + rows), status bar
            var detail = SelectedDetail();
            var detailLines = detail?.Lines() ?? new List<(string Label, string Text)>();
            var secondaryRows = _secondaryHost != null ? 2 + 4 + Math.Max(1, SecondaryModels?.Count ?? 1) : 0;
            var fixedHeight = (systemRows > 0 ? 2 + systemRows : 0) + (deviceRows > 0 ? 4 + deviceRows : 0) + (2 + 4 + modelRows) + secondaryRows + 1 +
                              (detail != null ? 2 + detailLines.Count : 0);
            var room = height - fixedHeight;
            // The second graph only when both keep at least 3 rows, and only with a reading to draw
            var second = _secondGraphMode is { } sm && sm != _remoteGraphMode && RemoteGraphModes().Contains(sm) && room >= 2 * (3 + 3)
                ? _secondGraphMode
                : null;
            _currentGraphHeight = second != null
                ? Math.Clamp(room / 2 - 3, MinGraphHeightChars, DefaultGraphHeightChars)
                : Math.Clamp(room - 3, MinGraphHeightChars, DefaultGraphHeightChars);

            // The frame is drawn off-screen and written line by line over the previous one: no cursor position is
            // read back from the terminal, and nothing flickers
            var frame = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiConsole.Profile.Capabilities.Ansi ? AnsiSupport.Yes : AnsiSupport.No,
                ColorSystem = (ColorSystemSupport)AnsiConsole.Profile.Capabilities.ColorSystem,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(frame),
            });
            console.Profile.Width = width;
            console.Profile.Height = height;
            console.Profile.Capabilities.Unicode = AnsiConsole.Profile.Capabilities.Unicode;

            if (systemRows > 0) RenderRemoteSystem(console, system!, width);
            if (deviceRows > 0) RenderRemoteDevices(console, devices!);
            RenderRemoteGraph(console, width, _remoteGraphMode, main: true);
            if (second is { } secondMode) RenderRemoteGraph(console, width, secondMode, main: false);
            RenderRemoteModels(console, width, secondary: false);
            // the details box goes under the table of the server the selected model is on
            if (detail != null && !_selectedOnSecondary) RenderModelDetail(console, detail, detailLines, width);
            if (_secondaryHost != null)
            {
                RenderRemoteModels(console, width, secondary: true);
                if (detail != null && _selectedOnSecondary) RenderModelDetail(console, detail, detailLines, width);
            }

            var lines = frame.ToString().Replace("\r", "").Split('\n');
            var output = new StringBuilder();
            for (var row = 0; row < height - 1; row++)
            {
                var line = row < lines.Length ? lines[row] : "";
                output.Append(line);
                // Up to the last column but one: a full line would wrap on some consoles
                output.Append(' ', Math.Max(0, width - VisibleLength(line)));
                if (row < height - 2) output.Append("\r\n");
            }
            // Home by escape code where the terminal takes them: .NET's SetCursorPosition writes nothing without terminfo
            if (AnsiConsole.Profile.Capabilities.Ansi)
                output.Insert(0, "\x1b[H");
            else
                Console.SetCursorPosition(0, 0);
            Console.Write(output.ToString());
            RenderStatusBar(width);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex AnsiCodes = new(@"\x1b\[[0-9;?]*[A-Za-z]|\x1b\][^\x07]*\x07", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static int VisibleLength(string line) => AnsiCodes.Replace(line, "").Length;

    private const double GiBf = 1073741824.0;

    /// <summary>A reading, or a dim "-" when the server has none (null is never shown as 0).</summary>
    private static string Reading(double? value, string format, string unit = "", string color = "white") =>
        value is { } v ? $"[{color}]{v.ToString(format, System.Globalization.CultureInfo.InvariantCulture)}{unit}[/]" : "[dim]-[/]";

    private static string Uptime(long seconds) =>
        seconds >= 86400 ? $"{seconds / 86400}d {seconds % 86400 / 3600}h" : seconds >= 3600 ? $"{seconds / 3600}h {seconds % 3600 / 60}m" : $"{seconds / 60}m";

    /// <summary>A used/total bar with the figures, or "-" when the server reports no total.</summary>
    private string UsageBar(ulong? used, ulong? total, int barWidth)
    {
        if (total == 0) return "[dim]none[/]";
        if (total is not > 0 || used is not { } u) return "[dim]-[/]";
        var pct = u * 100.0 / total.Value;
        var color = pct < 50 ? "green" : pct < 80 ? "yellow" : "red";
        return $"{CreateProgressBarString(pct, barWidth, color)} [{color}]{u / GiBf:F1}[/]/{total.Value / GiBf:F1}G";
    }

    /// <summary>The remote host and the server's processes (xOllama system telemetry), as the server reads them.</summary>
    private void RenderRemoteSystem(IAnsiConsole console, RemoteSystem system, int width)
    {
        var lines = new List<string>();
        var header = "[bold]System[/]";
        if (system.Host is { } host)
        {
            var about = new List<string>();
            if (host.Hostname.Length > 0) about.Add(Markup.Escape(host.Hostname));
            if (host.Os.Length > 0) about.Add(Markup.Escape(host.Arch.Length > 0 ? $"{host.Os}/{host.Arch}" : host.Os));
            if (host.UptimeSeconds is { } up) about.Add($"up {Uptime(up)}");
            if (about.Count > 0) header += $" ── [white]{string.Join(" · ", about)}[/]";

            var cpuColor = host.CpuPct is { } c ? (c < 50 ? "green" : c < 80 ? "yellow" : "red") : "white";
            var cpu = host.CpuPct is { } pct
                ? $"{CreateProgressBarString(pct, 10, cpuColor)} {Reading(pct, "F0", "%", cpuColor)}"
                : "[dim]-[/]";
            if (host.CpuCount is { } cores) cpu += $" [dim]of {cores}[/]";
            var parts = new List<string>
            {
                $"[bold]CPU[/] {cpu}",
                $"[bold]MEM[/] {UsageBar(host.MemUsed, host.MemTotal, 10)}",
                $"[bold]SWP[/] {UsageBar(host.SwapUsed, host.SwapTotal, 10)}",
            };
            if (host.Load is { Length: > 0 } load && load.All(double.IsFinite))
                parts.Add($"[bold]Load[/] [white]{string.Join(" ", load.Select(l => l.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)))}[/]");
            lines.Add(FitParts(parts, width - 4));
        }
        if (system.Server is { } server)
        {
            var parts = new List<string>
            {
                $"[bold]Server[/] {Reading(server.CpuPct, "F0", "% CPU", "aqua")} · {Reading(server.Rss / GiBf, "F1", "G RSS")}" +
                (server.Procs is { } procs ? $" · [white]{procs}[/] procs" : ""),
            };
            // The engines and runners serving models, busiest first
            foreach (var child in server.Children.Where(c => c.Model.Length > 0).OrderByDescending(c => c.CpuPct ?? -1))
                parts.Add($"[dim]{Markup.Escape(child.Model)}[/] {Reading(child.CpuPct, "F0", "%")} {Reading(child.Rss / GiBf, "F1", "G")}");
            lines.Add(FitParts(parts, width - 4));
        }
        string source;
        if (_remoteData?.LocalReadings == true)
        {
            source = "this machine" + (_gpuDriverInfo.Length > 0 ? $" · {Markup.Escape(_gpuDriverInfo)}" : "");
        }
        else
        {
            var age = system.AsOf is { } asOf ? Math.Max(0, (int)(DateTime.UtcNow - asOf).TotalSeconds) : 0;
            source = $"from the server, {age}s ago";
        }
        console.Write(new Panel(new Markup(string.Join("\n", lines)))
            .Header($"{header} ── [dim]{source}[/]")
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.Blue)
            .Expand());
    }

    /// <summary>Joins markup parts with " │ " up to the width the line has; parts that would not fit are left out.</summary>
    private static string FitParts(List<string> parts, int width)
    {
        var line = new StringBuilder();
        var used = 0;
        foreach (var part in parts)
        {
            var length = Markup.Remove(part).Length + (used > 0 ? 3 : 0);
            if (used > 0 && used + length > width) break;
            if (used > 0) line.Append(" [dim]│[/] ");
            line.Append(part);
            used += length;
        }
        return line.ToString();
    }

    /// <summary>
    /// The server's GPUs as it reports them (xOllama): live readings with system telemetry, else the device list
    /// refreshed at most once a minute.
    /// </summary>
    private void RenderRemoteDevices(IAnsiConsole console, List<RemoteDevice> devices)
    {
        var age = _remoteData?.DevicesAsOf is { } asOf ? Math.Max(0, (int)(DateTime.UtcNow - asOf).TotalSeconds) : 0;
        var live = devices.Any(d => d.Telemetry != null);
        var table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Cyan1)
            .Expand()
            .AddColumn(new TableColumn("[bold]GPU[/]").Centered().NoWrap())
            .AddColumn(new TableColumn("[bold]Name[/]").NoWrap())
            .AddColumn(new TableColumn("[bold]Backend[/]").Centered().NoWrap())
            .AddColumn(new TableColumn("[bold]Engine[/]").Centered().NoWrap());
        if (live)
        {
            // One line per GPU: a wrapped cell would push the frame past the screen
            table.AddColumn(new TableColumn("[bold]VRAM used[/]").NoWrap())
                .AddColumn(new TableColumn("[bold]Util[/]").RightAligned().NoWrap())
                .AddColumn(new TableColumn("[bold]Temp[/]").RightAligned().NoWrap())
                .AddColumn(new TableColumn("[bold]Power[/]").RightAligned().NoWrap())
                .AddColumn(new TableColumn("[bold]MHz[/]").RightAligned().NoWrap())
                .AddColumn(new TableColumn("[bold]Fan[/]").RightAligned().NoWrap())
                .AddColumn(new TableColumn("[bold]PCIe[/]").Centered().NoWrap());
        }
        else
        {
            table.AddColumn(new TableColumn($"[bold]VRAM used[/] [dim](server, {age}s ago, R=refresh)[/]").NoWrap())
                .AddColumn(new TableColumn("[bold]Free[/]").RightAligned());
        }

        var index = 0;
        foreach (var d in devices)
        {
            // a GPU the server does not use has no backend; without the server's device list that is unknown
            var used = d.Backend.Length > 0 || !d.BackendKnown;
            var name = Markup.Escape(d.Name) + (d.Integrated ? " [dim](integrated)[/]" : "") + (used ? "" : " [dim](not used)[/]");
            var row = new List<string>
            {
                $"{index++}",
                name,
                Markup.Escape(d.Backend.Length > 0 ? d.Backend : "-"),
                Markup.Escape(d.Engine.Length > 0 ? d.Engine : "-"),
                UsageBar(d.UsedMemory, d.TotalMemory, live ? 10 : 20),
            };
            if (live)
            {
                var t = d.Telemetry;
                var util = t?.UtilPct;
                row.Add(Reading(util, "F0", "%", util is { } u ? (u < 50 ? "green" : u < 80 ? "yellow" : "red") : "white"));
                row.Add(Reading(t?.TempC, "F0", "°C", t?.TempC is { } c ? (c < 70 ? "green" : c < 85 ? "yellow" : "red") : "white"));
                row.Add(t?.PowerW is { } w
                    ? Reading(w, "F0", "") + (t.PowerLimitW is { } lim ? $"[dim]/{lim:F0}[/]" : "") + "W"
                    : "[dim]-[/]");
                row.Add(Reading(t?.ClockMhz, "F0"));
                row.Add(Reading(t?.FanPct, "F0", "%"));
                row.Add(t?.LinkGen is { } gen
                    // What the bus runs at now (an idle card often drops to a lower generation), then its maximum
                    ? $"[white]{gen}x{t.LinkWidth?.ToString() ?? "?"}[/]" +
                      (t.LinkMaxGen is { } mg && (mg != gen || t.LinkMaxWidth != t.LinkWidth) ? $"[dim]/{mg}x{t.LinkMaxWidth?.ToString() ?? "?"}[/]" : "")
                    : "[dim]-[/]");
            }
            else
            {
                row.Add(d.FreeMemory is { } free ? $"{free / GiBf:F1}G" : "[dim]-[/]");
            }
            table.AddRow(row.ToArray());
        }
        console.Write(table);
    }

    private void RenderRemoteGraph(IAnsiConsole console, int width, RemoteGraphMode mode, bool main)
    {
        var graphWidthChars = Math.Max(40, width - 4);
        var expectedDataPoints = GetExpectedDataPoints();
        var models = _loadedModels ?? new List<RunningModel>();
        var engine = _remoteData?.Engine ?? new Dictionary<string, RemoteEngineStats>();

        string key, label, value;
        switch (mode)
        {
            case RemoteGraphMode.Ram:
                key = "r_ram";
                label = "Loaded models, memory outside VRAM";
                value = FormatGiB(models.Sum(m => ModelMemory(m).Ram));
                break;
            case RemoteGraphMode.Tokens:
                key = "r_tps";
                label = "Generation speed";
                var tps = engine.Values.Where(e => e.TokensPerSecond.HasValue).ToList();
                value = tps.Count > 0 ? $"{tps.Sum(e => e.TokensPerSecond!.Value):F1} tok/s" : "n/a";
                // the instant reading jumps; the average of the last 30 s while generating is the one to compare
                if (_tpsAverage.Average is { } avg) value += $" · avg {avg:F1}";
                break;
            case RemoteGraphMode.Slots:
                key = "r_slots";
                label = "Busy slots";
                var slots = engine.Values.Where(e => e.SlotsTotal.HasValue).ToList();
                value = slots.Count > 0 ? $"{slots.Sum(e => e.SlotsBusy ?? 0)}/{slots.Sum(e => e.SlotsTotal!.Value)}" : "n/a";
                break;
            case RemoteGraphMode.GpuUtil or RemoteGraphMode.GpuPower or RemoteGraphMode.GpuTemp or RemoteGraphMode.GpuVram
                or RemoteGraphMode.GpuClock or RemoteGraphMode.GpuFan when SelectedRemoteGpu is { } gpu:
                var gpuIndex = _remoteData!.Devices!.IndexOf(gpu);
                var t = gpu.Telemetry!;
                (label, value) = mode switch
                {
                    RemoteGraphMode.GpuUtil => ("Utilization", t.UtilPct is { } u ? $"{u:F0}%" : "n/a"),
                    RemoteGraphMode.GpuPower => ("Power", t.PowerW is { } w ? $"{w:F0} W" : "n/a"),
                    RemoteGraphMode.GpuVram => ("VRAM used", gpu.UsedMemory is { } vu && gpu.TotalMemory is > 0
                        ? $"{vu / GiBf:F1}/{gpu.TotalMemory.Value / GiBf:F1} GB" : "n/a"),
                    RemoteGraphMode.GpuClock => ("Clock", t.ClockMhz is { } mhz ? $"{mhz:F0} MHz" : "n/a"),
                    RemoteGraphMode.GpuFan => ("Fan", t.FanPct is { } fan ? $"{fan:F0}%" : "n/a"),
                    _ => ("Temperature", t.TempC is { } c ? $"{c:F0} °C" : "n/a"),
                };
                label = $"GPU {gpuIndex} {Markup.Escape(gpu.Name)} {label}";
                GpuGraph(gpu, mode);
                key = GpuGraphKey(gpu, mode);
                break;
            case RemoteGraphMode.HostCpu:
                key = "r_hcpu";
                label = "Host CPU (all cores)";
                value = _remoteData?.System?.Host?.CpuPct is { } hc ? $"{hc:F0}%" : "n/a";
                break;
            case RemoteGraphMode.HostMem:
                key = "r_hmem";
                label = "Host memory";
                value = _remoteData?.System?.Host is { MemTotal: > 0, MemUsed: { } mu } h ? $"{mu / GiBf:F1}/{h.MemTotal!.Value / GiBf:F1} GB" : "n/a";
                break;
            case RemoteGraphMode.ServerCpu:
                key = "r_scpu";
                label = "Server processes CPU (100% = one core)";
                value = _remoteData?.System?.Server?.CpuPct is { } sc ? $"{sc:F0}%" : "n/a";
                break;
            case RemoteGraphMode.ServerMem:
                key = "r_smem";
                label = "Server processes memory (RSS)";
                value = _remoteData?.System?.Server?.Rss is { } sr ? $"{sr / GiBf:F1} GB" : "n/a";
                break;
            case RemoteGraphMode.KvHost:
                key = "r_kvhost";
                label = "KV rolling window, host RAM";
                value = _remoteData?.KvHostBytes is { Count: > 0 } kvHost ? FormatGiB((long)kvHost.Values.Sum(b => (double)b)) : "n/a";
                break;
            default:
                key = "r_vram";
                label = "Loaded models, VRAM";
                var vram = models.Sum(m => ModelMemory(m).Vram);
                var total = _remoteData?.Devices?.Where(d => !d.Integrated && d.Backend.Length > 0).Sum(d => (long)(d.TotalMemory ?? 0)) ?? 0;
                value = total > 0 ? $"{FormatGiB(vram)}/{FormatGiB(total)}" : FormatGiB(vram);
                break;
        }

        var content = new StringBuilder();
        foreach (var line in _graphs[key].Render(graphWidthChars, expectedDataPoints, _currentGraphHeight))
            content.AppendLine(line);
        content.Append(RenderTimeAxisString(graphWidthChars));

        var keys = main ? $"I=Toggle{(TelemetryDevices.Count > 1 ? ", G=GPU" : "")}" : "O=Toggle";
        console.Write(new Panel(new Markup(content.ToString()))
            .Header($"[green][[{value}]][/]──[bold {(main ? "yellow" : "dodgerblue1")}]{label}[/]──[dim]({keys})[/]")
            .Border(BoxBorder.Rounded)
            .BorderColor(main ? Color.Yellow : Color.DodgerBlue1)
            .Expand());
    }

    private void RenderRemoteModels(IAnsiConsole console, int width, bool secondary)
    {
        var data = secondary ? _secondaryData : _remoteData;
        var connected = secondary ? data?.Connected == true : _ollamaConnected;
        var loaded = secondary ? SecondaryModels : _loadedModels;
        var host = secondary ? _secondaryHost! : _ollamaHost;
        var xollama = data?.Flavor == ServerFlavor.XOllama;
        var osyncVer = secondary ? "[dim]secondary[/]" : $"[cyan]osync {OsyncProgram.GetFullVersion()}[/]";
        var flavor = data != null && data.Flavor != ServerFlavor.Unknown ? OllamaServer.DisplayName(data.Flavor) : "Ollama";
        var where = secondary ? "Secondary " : _remote ? "Remote " : "";

        string title;
        if (connected && data != null)
        {
            var ver = data.Version.Length > 0 ? $"[magenta]v{Markup.Escape(data.Version)}[/] " : "";
            title = secondary || _remote
                ? $"[bold magenta]{where}{flavor}[/] ── {ver}[green]●[/] [white]{Markup.Escape(host)}[/] [dim]RTT {data.RoundTripMs:F0} ms[/] ── {osyncVer}"
                : $"[bold magenta]{flavor}[/] ── {ver}[green]●[/] Connected to [white]{Markup.Escape(host)}[/] ── {osyncVer}";
            var info = new List<string>();
            if (data.StoredModels is { } stored)
                info.Add($"{stored} models stored ({FormatGiB(data.StoredBytes ?? 0)})");
            if (data.CloudDisabled is { } disabled)
                info.Add(disabled ? "cloud off" : "cloud on");
            if (xollama && data.Devices is { Count: 0 })
                info.Add("no GPU reported");
            title += "\n[dim]" + (info.Count > 0 ? string.Join(" · ", info) : " ") + "[/]";
        }
        else
        {
            title = $"[bold magenta]{where}{flavor}[/] ── [red]●[/] Not connected [dim]({Markup.Escape(host)})[/] ── {osyncVer}\n ";
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Magenta1)
            .Title(new TableTitle(title))
            .Expand();

        // Every column but Model is as wide as its header or widest cell, so none of them wraps ("unknown" in Quant,
        // "12.3 GB 100%" in RAM); Model takes what is left and its names are cut to fit.
        var headers = new List<(string Title, Justify Align)>
        {
            ("Model", Justify.Left), ("ID", Justify.Center), ("Param", Justify.Center), ("Quant", Justify.Center),
            (xollama ? "Engine" : "Runner", Justify.Center), ("VRAM", Justify.Right), ("RAM", Justify.Right),
            ("Context", Justify.Center),
        };
        if (xollama)
            headers.AddRange([("Slots", Justify.Center), ("tok/s", Justify.Center)]);
        headers.Add(("Expires", Justify.Center));

        // Cells as markup, the model name still plain (it is cut once its width is known)
        var rows = new List<(string Name, bool Selected, string[] Cells)>();
        if (connected && loaded is { Count: > 0 })
        {
            foreach (var model in loaded)
            {
                RemoteEngineStats? stats = null;
                data?.Engine.TryGetValue(model.Name ?? "", out stats);

                var (vramCell, ramCell) = MemoryCells(ModelMemory(model, data), stats?.Process?.IsSpilled == true);

                var runner = xollama ? stats?.Engine ?? "" : model.Runner ?? "";
                var ctx = model.ContextLength > 0 ? model.ContextLength.ToString() : model.Details?.Format == "media" ? "media" : "N/A";
                var cells = new List<string>
                {
                    "",
                    $"[dim]{GetShortDigest(model.Digest)}[/]",
                    $"[white]{Markup.Escape(model.Details?.ParameterSize is { Length: > 0 } p ? p : "N/A")}[/]",
                    $"[white]{Markup.Escape(model.Details?.QuantizationLevel is { Length: > 0 } q ? q : "-")}[/]",
                    $"[white]{Markup.Escape(runner.Length > 0 ? runner : "-")}[/]",
                    vramCell,
                    ramCell,
                    $"[white]{ctx}[/]",
                };
                if (xollama)
                {
                    var slots = stats?.SlotsTotal is { } total ? $"{stats.SlotsBusy ?? 0}/{total}" : "-";
                    if (stats?.PressureActive == true)
                        slots = $"[red]{slots}![/]";  // the engine is refusing bookings right now
                    cells.Add(stats?.SlotsBusy > 0 ? $"[orange1]{slots}[/]" : $"[white]{slots}[/]");
                    cells.Add(stats?.TokensPerSecond is { } tps ? $"[aqua]{tps:F1}[/]" : "[dim]-[/]");
                }
                cells.Add($"[yellow]{FormatUntil(model.ExpiresAt)}[/]");
                rows.Add((model.Name ?? "",
                    _selectedOnSecondary == secondary && string.Equals(model.Name, _selectedModel, StringComparison.OrdinalIgnoreCase),
                    cells.ToArray()));
            }
        }

        var widths = ColumnWidths(headers.Select(h => h.Title).ToList(), rows.Select(r => r.Cells).ToList(), width, out var showId);
        for (var i = 0; i < headers.Count; i++)
        {
            if (i == 1 && !showId) continue;
            table.AddColumn(new TableColumn($"[bold]{headers[i].Title}[/]") { Alignment = headers[i].Align }.Width(widths[i]).NoWrap());
        }

        if (rows.Count > 0)
        {
            foreach (var (fullName, selected, cells) in rows)
            {
                var name = fullName.Length > widths[0] ? TruncateString(fullName, widths[0]) : fullName;
                cells[0] = selected ? $"[black on aqua]{Markup.Escape(name)}[/]" : $"[white]{Markup.Escape(name)}[/]";
                table.AddRow(showId ? cells : cells.Where((_, i) => i != 1).ToArray());
            }
        }
        else
        {
            table.AddRow(Enumerable.Range(0, headers.Count - (showId ? 0 : 1)).Select(i => i == 0 ? "[dim]No models loaded[/]" : "[dim]-[/]").ToArray());
        }

        console.Write(table);
    }

    /// <summary>
    /// Content widths of the models table's columns (Model first, ID second): every column but Model as wide as its
    /// header or widest cell (markup removed), Model the rest of <paramref name="width"/>. Each column adds 2 of padding
    /// and 1 of border, plus the last border. The ID goes first when the name would get less than 30, and Model never
    /// gets less than 16 (the table then overflows: the terminal is too narrow for the other columns).
    /// </summary>
    internal static int[] ColumnWidths(IReadOnlyList<string> headers, IReadOnlyList<string[]> rows, int width, out bool showId)
    {
        var widths = new int[headers.Count];
        for (var i = 1; i < headers.Count; i++)
            widths[i] = Math.Max(headers[i].Length, rows.Select(r => Markup.Remove(r[i]).Length).DefaultIfEmpty(0).Max());
        widths[0] = width - widths.Skip(1).Sum() - 3 * headers.Count - 1;
        showId = widths[0] >= 30;
        if (!showId) widths[0] += widths[1] + 3;
        widths[0] = Math.Max(16, widths[0]);
        return widths;
    }

    /// <summary>
    /// The VRAM and RAM cells of a model's row, as `ollama ps` splits it: the size in VRAM, and the size and share in
    /// system RAM ("2.4 GB 15%"), yellow when some is in RAM and red when the driver spilled VRAM to RAM.
    /// </summary>
    internal static (string Vram, string Ram) MemoryCells(MemorySplit split, bool spilled)
    {
        var vram = $"[green]{Markup.Escape(ModelDetail.Gb(split.Vram))}[/]";
        if (split.Ram <= 0)
            return (vram, "[dim]0%[/]");
        var pct = split.RamPct < 1 ? "<1%" : $"{split.RamPct:F0}%";
        var color = spilled ? "red" : split.RamPct >= 1 ? "yellow" : "dim";
        return (vram, $"[{color}]{Markup.Escape(ModelDetail.Gb(split.Ram))} {pct}[/]");
    }

    /// <summary>The selected model's details: at most six lines under the models table, each cut to the width.</summary>
    private static void RenderModelDetail(IAnsiConsole console, ModelDetail detail, List<(string Label, string Text)> lines, int width)
    {
        var labelWidth = Math.Max(6, lines.Max(l => l.Label.Length));
        var room = Math.Max(10, width - 4 - labelWidth - 1);
        var body = string.Join("\n", lines.Select(l =>
        {
            var text = l.Text.Length > room ? l.Text[..(room - 1)] + "…" : l.Text;
            var escaped = Markup.Escape(text);
            if (text.Contains("SPILLED")) escaped = escaped.Replace("SPILLED", "[red bold]SPILLED[/]");
            if (text.Contains("didn't fit")) escaped = escaped.Replace("didn't fit", "[yellow bold]didn't fit[/]");
            return $"[aqua]{Markup.Escape(l.Label.PadRight(labelWidth))}[/] {escaped}";
        }));
        console.Write(new Panel(new Markup(body))
            .Header($"[black on aqua] {Markup.Escape(detail.Name)} [/][dim]──(Up/Down=Model, U=Unload, Esc=Close)[/]")
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.Aqua)
            .Expand());
    }

    private static string FormatGiB(long bytes) => $"{bytes / 1073741824.0:F1} GB";
}

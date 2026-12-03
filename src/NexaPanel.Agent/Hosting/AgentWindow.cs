using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;
using NexaPanel.Agent.Configuration;

namespace NexaPanel.Agent.Hosting;

internal sealed class AgentWindow : Form
{
    private readonly LocalState store;
    private AgentConfiguration configuration;
    private readonly Icon brandIcon = new(typeof(AgentWindow), "NexaPanel.ico");
    private readonly Icon trayIcon;
    private readonly NotifyIcon tray;
    private readonly TextBox server = new() { Dock = DockStyle.Fill };
    private readonly TextBox name = new() { Dock = DockStyle.Fill };
    private readonly TextBox volumes = new() { Dock = DockStyle.Fill };
    private readonly ComboBox interval = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly CheckBox startup = new() { Text = "Iniciar ao entrar no Windows", AutoSize = true };
    private readonly CheckBox media = new() { Text = "Permitir controle do player", AutoSize = true };
    private readonly CheckBox audio = new() { Text = "Permitir controle de volume e mudo", AutoSize = true };
    private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(500, 0) };
    private readonly TextBox pairingCode = new() { ReadOnly = true, TextAlign = HorizontalAlignment.Center, Width = 130 };
    private readonly Button connect = new() { Text = "Salvar e conectar", AutoSize = true };
    private readonly Button pair = new() { Text = "Solicitar pareamento", AutoSize = true };
    private readonly Button stop = new() { Text = "Pausar", AutoSize = true, Enabled = false };
    private readonly Button browser = new() { Text = "Abrir administração", AutoSize = true };
    private CancellationTokenSource? cancellation;
    private bool exit;
    private bool closeAfterWorker;
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "NexaPanelAgent";

    public AgentWindow(LocalState store, AgentConfiguration configuration, bool background)
    {
        this.store = store;
        this.configuration = configuration;
        Text = $"NexaPanel Agent {Program.AppVersion}";
        Icon = brandIcon;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(570, 0);
        MinimumSize = new Size(525, 0);
        AutoSize = true;
        ShowInTaskbar = !background;
        if (background) WindowState = FormWindowState.Minimized;
        server.Text = configuration.ServerUrl ?? "";
        server.PlaceholderText = "https://nexapanel.exemplo.com";
        name.Text = configuration.ComputerName;
        volumes.Text = configuration.Volumes;
        interval.Items.AddRange(["5 segundos", "1 segundo"]);
        interval.SelectedIndex = configuration.IntervalSeconds == 1 ? 1 : 0;
        media.Checked = configuration.AllowMedia;
        audio.Checked = configuration.AllowAudio;
        using (var key = Registry.CurrentUser.OpenSubKey(StartupKey))
            startup.Checked = key?.GetValue(StartupName) is string;

        var fields = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(14), ColumnCount = 2 };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow("Servidor", server);
        AddRow("Nome do computador", name);
        AddRow("Volumes fixos (ex. C:, D:)", volumes);
        AddRow("Intervalo de coleta", interval);
        AddRow("Código de pareamento", pairingCode);
        AddRow("Estado", status);
        AddRow("", startup);
        AddRow("Controle remoto", media);
        AddRow("", audio);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        fields.Controls.Add(buttons, 0, fields.RowCount++);
        fields.SetColumnSpan(buttons, 2);
        buttons.Controls.AddRange([connect, pair, stop, browser]);
        Controls.Add(fields);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir NexaPanel Agent", null, (_, _) => Open());
        menu.Items.Add("Sair", null, (_, _) => { exit = true; Close(); });
        trayIcon = new Icon(brandIcon, SystemInformation.SmallIconSize);
        tray = new NotifyIcon { Icon = trayIcon, Text = "NexaPanel Agent", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Open();
        startup.CheckedChanged += (_, _) => SetStartup();
        media.CheckedChanged += (_, _) => SaveControlPermissions();
        audio.CheckedChanged += (_, _) => SaveControlPermissions();
        connect.Click += async (_, _) => await SaveAndRunAsync(false);
        pair.Click += async (_, _) => await SaveAndRunAsync(true);
        stop.Click += (_, _) => cancellation?.Cancel();
        browser.Click += (_, _) => OpenAdmin();
        Shown += async (_, _) =>
        {
            if (background) Hide();
            if (configuration.IsValid() && configuration.ServerUrl is not null) await RunAsync(false);
            else ShowStatus(new("Informe o endereço do servidor para começar."));
        };

        void AddRow(string label, Control input)
        {
            int row = fields.RowCount++;
            fields.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            fields.Controls.Add(input, 1, row);
        }
    }

    private async Task SaveAndRunAsync(bool enroll)
    {
        var candidate = new AgentConfiguration { ServerUrl = server.Text.Trim(), ComputerName = name.Text.Trim(),
            Volumes = volumes.Text.Trim(), IntervalSeconds = interval.SelectedIndex == 1 ? 1 : 5,
            AllowMedia = media.Checked, AllowAudio = audio.Checked };
        if (!candidate.IsValid() || AgentConfiguration.ParseServer(candidate.ServerUrl) is null)
        {
            ShowStatus(new("Informe um endereço HTTPS, um nome de até 64 bytes e volumes como C:, D:. HTTP é aceito neste computador via localhost."));
            return;
        }
        try { store.Save(candidate); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus(new("Não foi possível salvar a configuração local."));
            return;
        }
        Volatile.Write(ref configuration, candidate);
        await RunAsync(enroll);
    }

    private void SaveControlPermissions()
    {
        var candidate = configuration with { AllowMedia = media.Checked, AllowAudio = audio.Checked };
        Volatile.Write(ref configuration, candidate);
        try { store.Save(candidate); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus(new("Permissão alterada nesta sessão. Não foi possível salvá-la para o próximo início."));
        }
    }

    private async Task RunAsync(bool enroll)
    {
        if (cancellation is not null) return;
        using var worker = new CancellationTokenSource();
        cancellation = worker;
        SetWorking(true);
        var progress = new Progress<AgentStatus>(value =>
        {
            if (cancellation == worker && !worker.IsCancellationRequested) ShowStatus(value);
        });
        try
        {
            var client = new AgentConnection(store, configuration, () => Volatile.Read(ref configuration), progress);
            await Task.Run(() => client.RunAsync(enroll, worker.Token), worker.Token);
        }
        catch (OperationCanceledException) when (worker.IsCancellationRequested)
        {
            ShowStatus(new("Coleta pausada."));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception or System.Text.Json.JsonException)
        {
            store.Log("Falha ao abrir ou persistir os dados locais.");
            ShowStatus(new("Não foi possível abrir ou salvar os dados locais."));
        }
        finally
        {
            cancellation = null;
            if (!IsDisposed)
            {
                if (closeAfterWorker) Close();
                else SetWorking(false);
            }
        }
    }

    private void SetWorking(bool running)
    {
        server.ReadOnly = name.ReadOnly = volumes.ReadOnly = running;
        interval.Enabled = connect.Enabled = pair.Enabled = !running;
        stop.Enabled = running;
    }

    private void SetStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
            if (!startup.Checked)
            {
                key.DeleteValue(StartupName, false);
                return;
            }
            var executable = Environment.ProcessPath ?? throw new IOException();
            var command = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? $"\"{executable}\" \"{Assembly.GetExecutingAssembly().Location}\" --background"
                : $"\"{executable}\" --background";
            key.SetValue(StartupName, command);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ShowStatus(new("Não foi possível alterar a inicialização com o Windows."));
        }
    }

    private void OpenAdmin()
    {
        var endpoint = AgentConfiguration.ParseServer(server.Text.Trim());
        if (endpoint is null)
        {
            ShowStatus(new("Informe o endereço do servidor."));
            return;
        }
        try { Process.Start(new ProcessStartInfo(new Uri(endpoint, "/#pareamento").AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { ShowStatus(new("Não foi possível abrir o navegador.")); }
    }

    private void Open()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ShowStatus(AgentStatus value)
    {
        if (IsDisposed) return;
        status.Text = value.Text;
        pairingCode.Text = value.PairingCode ?? "";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        else if (cancellation is not null)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                closeAfterWorker = true;
            }
            cancellation.Cancel();
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
            trayIcon.Dispose();
        }
        base.Dispose(disposing);
        if (disposing) brandIcon.Dispose();
    }
}

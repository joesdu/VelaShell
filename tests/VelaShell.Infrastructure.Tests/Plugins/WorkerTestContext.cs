using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Capabilities;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Infrastructure.Tests.Plugins;

internal static class WorkerTestContext
{
    internal static PluginContext Create(TestPluginContext fake) => new()
    {
        PluginId = fake.PluginId,
        PluginVersion = fake.PluginVersion,
        DataDirectory = fake.DataDirectory,
        Host = fake.Host,
        Log = fake.Log,
        Storage = fake.Storage,
        TimeSeries = fake.TimeSeries,
        Sessions = fake.Sessions,
        RemoteFs = fake.RemoteFs,
        RemoteExec = fake.RemoteExec,
        RemoteTunnel = fake.RemoteTunnel,
        Network = fake.Network,
        TerminalView = fake.TerminalView,
        Commands = fake.Commands,
        Events = new PluginEventHub(fake.Log, null, null, null),
        Theme = new StaticHostTheme(),
        Ui = fake.Ui,
        Secrets = fake.Secrets,
        Clipboard = fake.Clipboard,
        Terminal = fake.Terminal,
        Protocols = fake.Protocols,
        Workspaces = fake.Workspaces,
        Shutdown = fake.Shutdown
    };
}

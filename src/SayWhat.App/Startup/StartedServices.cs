using SayWhat.Core.Diagnostics;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;

namespace SayWhat.App.Startup;

public sealed record StartedServices(AppSettings Settings, DiagnosticsLog Diagnostics, StateDatabase? State);

// AcerToolkit.Service.exe: the Acer Toolkit service, which Windows starts at boot. It owns the hardware and serves the app
// over the pipe. "--service <settings.json>" is what 1.0.2-beta.4 and beta.5 registered it with: the argument is ignored,
// and Setup registers it again without one.
return AcerToolkit.Service.ServiceHost.Run();

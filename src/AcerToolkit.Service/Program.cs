using AcerToolkit.Lib.Platform;

// AcerToolkit.Service.exe --service "<settings.json>": only the Service Control Manager starts it (see KeyboardService).
// AcerToolkit.Service.exe --once "<settings.json>": sends the lighting once and exits, to try it by hand (as administrator).
if (KeyboardService.SettingsPathFrom(args) is { } settings)
    return KeyboardService.Run(settings);
if (KeyboardService.SettingsPathFrom(args, KeyboardService.OnceArgument) is { } once)
    return KeyboardService.RunOnce(once, "sent by hand");
return 1;

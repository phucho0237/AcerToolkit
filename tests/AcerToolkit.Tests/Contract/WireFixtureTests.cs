using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Ipc;
using AcerToolkit.Lib.Settings;
using Nerdbank.Streams;
using StreamJsonRpc;

namespace AcerToolkit.Tests.Contract;

/// <summary>
/// The pipe's messages, as the app sends them and the C# service answers, for every method and event of
/// <see cref="IToolkitService"/>, and the settings file as the service writes and reads it. They are the fixtures of the
/// Rust service's contract tests (rust/crates/acertoolkit-contract/tests/fixtures), which prove it speaks the same JSON.
/// <para>
/// Normally this checks that the fixtures in the repository are still what C# sends, so a change to the contract's types
/// can't go unnoticed. To write them again (after such a change), from the repository root:
/// <c>$env:ACERTOOLKIT_RECORD_FIXTURES = "1"; dotnet test AcerToolkit.sln -c Release --filter WireFixtureTests</c>
/// </para>
/// </summary>
public sealed partial class WireFixtureTests
{
    private static bool Recording => Environment.GetEnvironmentVariable("ACERTOOLKIT_RECORD_FIXTURES") == "1";

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [Fact]
    public async Task The_wire_fixtures_are_what_the_CSharp_service_sends()
    {
        TestLog.Use();
        var recorded = await RecordWireAsync();
        Check(Path.Combine(FixtureRoot, "wire"), recorded.ToDictionary(r => r.Key + ".json", r => r.Value));
    }

    [Fact]
    public void The_settings_fixtures_are_what_the_CSharp_service_writes_and_reads()
    {
        TestLog.Use();
        Check(Path.Combine(FixtureRoot, "settings"), RecordSettings());
    }

    /// <summary>Who may use the pipe: the security descriptor the service gives it, in SDDL.</summary>
    [Fact]
    public void The_pipe_security_fixture_is_the_CSharp_services()
    {
        var sddl = ToolkitPipe.Security().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.All);
        Check(Path.Combine(FixtureRoot, "pipe"), new Dictionary<string, string> { ["security.sddl"] = sddl + "\n" });
    }

    /// <summary>
    /// The capabilities probe as the C# service logs it ("Capabilities:"), against the tests' fake firmware taking every
    /// call and refusing most. The SMBIOS line is this PC's, so it is left out.
    /// </summary>
    [Fact]
    public void The_capabilities_fixtures_are_what_the_CSharp_probe_logs()
    {
        TestLog.Use();
        var files = new Dictionary<string, string>();
        foreach (var (name, refused) in new (string Name, string[] Refused)[]
        {
            ("taking", []),
            ("refusing", ["GetGamingSysInfo", "GetGamingMiscSetting", "GetFunction", "GetGamingProfile"]),
        })
        {
            var transport = new FakeTransport();
            transport.Refused.UnionWith(refused);
            var caps = DeviceCapabilities.Probe(new AcerDevice(transport));
            files[name + ".txt"] = SmbiosLine().Replace(caps.Diagnostics, "SMBIOS (this PC's)");
            files[name + ".json"] = JsonSerializer.Serialize(caps with { Diagnostics = "" }, Pretty) + "\n";
        }
        Check(Path.Combine(FixtureRoot, "capabilities"), files);
    }

    [GeneratedRegex("SMBIOS gaming interface [^\r\n]*")]
    private static partial Regex SmbiosLine();

    // --- the pipe ---------------------------------------------------------------------------

    /// <summary>
    /// Serves the fake as the service serves its engine (<see cref="PipeServer"/>: the same JSON-RPC setup, the size limit,
    /// events sent to clients), and calls it through the app's own proxy (<see cref="ToolkitPipe.ConnectAsync"/>), over a
    /// stream that keeps every byte each way.
    /// </summary>
    private static async Task<SortedDictionary<string, string>> RecordWireAsync()
    {
        var fixtures = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var fake = new FakeToolkitService();
        var (clientEnd, serviceEnd) = FullDuplexStream.CreatePair();

        using var service = ToolkitPipe.CreateRpc(new MessageSizeLimitStream(serviceEnd, ToolkitPipe.MaxRequestBytes));
        service.AddLocalRpcTarget<IToolkitService>(fake, new JsonRpcTargetOptions { NotifyClientOfEvents = true, DisposeOnDisconnect = false });
        service.StartListening();

        var tap = new TapStream(clientEnd);
        using var client = ToolkitPipe.CreateRpc(tap);
        var app = client.Attach<IToolkitService>();
        client.StartListening();

        async Task Call(string name, Func<Task> call)
        {
            tap.Mark();
            await call();
            var (sent, received) = tap.Messages();
            Assert.Single(sent);
            Assert.Single(received);
            fixtures.Add(name, Exchange(sent[0], received[0]));
        }

        async Task Calls(string suffix)
        {
            await Call("GetSnapshotAsync" + suffix, () => app.GetSnapshotAsync());
            await Call("ImportSettingsAsync" + suffix, () => app.ImportSettingsAsync(fake.Nulls ? FakeToolkitService.DefaultSettings() : FakeToolkitService.Settings()));
            await Call("ReadPowerModeAsync" + suffix, () => app.ReadPowerModeAsync());
            await Call("GetCoolBoostAsync" + suffix, () => app.GetCoolBoostAsync());
            await Call("PreviewLightingAsync" + suffix, () => app.PreviewLightingAsync(FakeToolkitService.Lighting()));
            await Call("ReadLightingAsync" + suffix, () => app.ReadLightingAsync());
            await Call("GetProfileAsync" + suffix, () => app.GetProfileAsync());
            await Call("GetBacklightAutoOffAsync" + suffix, () => app.GetBacklightAutoOffAsync());
            await Call("GetBatteryHealthAsync" + suffix, () => app.GetBatteryHealthAsync());
            await Call("SetChargeLimitAsync" + suffix, () => app.SetChargeLimitAsync(!fake.Nulls));
            await Call("SetCalibrationAsync" + suffix, () => app.SetCalibrationAsync(!fake.Nulls));
            await Call("GetUsbChargingAsync" + suffix, () => app.GetUsbChargingAsync());
            await Call("SetUsbChargingAsync" + suffix, () => app.SetUsbChargingAsync(!fake.Nulls, fake.Nulls ? 0 : 20));
            await Call("GetBootAnimationAsync" + suffix, () => app.GetBootAnimationAsync());
            await Call("SetBootAnimationAsync" + suffix, () => app.SetBootAnimationAsync(!fake.Nulls));
            await Call("GetBootLogoAsync" + suffix, () => app.GetBootLogoAsync());
            await Call("SetBootLogoAsync" + suffix, () => app.SetBootLogoAsync(fake.Nulls ? [] : FakeToolkitService.Gif));
            await Call("RestoreBootLogoAsync" + suffix, () => app.RestoreBootLogoAsync());
            await Call("GetGpuModeAsync" + suffix, () => app.GetGpuModeAsync());
            await Call("SetGpuModeAsync" + suffix, () => app.SetGpuModeAsync(fake.Nulls ? GpuMode.Hybrid : GpuMode.Discrete));
            await Call("ReadGpuClocksAsync" + suffix, () => app.ReadGpuClocksAsync());
            await Call("GetGpuProcessesAsync" + suffix, () => app.GetGpuProcessesAsync());
        }

        // The methods without an answer, once each.
        await Call("SetSettingsAsync", () => app.SetSettingsAsync(FakeToolkitService.Settings()));
        await Call("SetSettingsAsync.defaults", () => app.SetSettingsAsync(FakeToolkitService.DefaultSettings()));
        await Call("ResetSettingsAsync", () => app.ResetSettingsAsync());
        await Call("SetPowerModeAsync", () => app.SetPowerModeAsync(OperatingMode.Turbo));
        await Call("CyclePowerModeAsync", () => app.CyclePowerModeAsync());
        await Call("SetFanModeAsync", () => app.SetFanModeAsync(FanMode.Curve, true));
        await Call("SetCoolBoostAsync", () => app.SetCoolBoostAsync(true));
        await Call("ApplyKeyboardPresetAsync", () => app.ApplyKeyboardPresetAsync(2, false));
        await Call("SetWindowsKeyEnabledAsync", () => app.SetWindowsKeyEnabledAsync(false));
        await Call("SetLcdOverdriveAsync", () => app.SetLcdOverdriveAsync(true));
        await Call("SetBacklightAutoOffAsync", () => app.SetBacklightAutoOffAsync(true));
        await Call("RunRuleAsync", () => app.RunRuleAsync(FakeToolkitService.Rule()));

        // Every answer filled in, then the other ones (null, empty, false, another state).
        await Calls("");
        fake.Nulls = true;
        await Calls(".null");

        // Events: each one with every member filled in, then with its nulls.
        foreach (var nulls in new[] { false, true })
        {
            fake.Nulls = nulls;
            var suffix = nulls ? ".null" : "";
            foreach (var (name, raise) in new (string, Action)[]
            {
                ("TelemetryUpdated", fake.RaiseTelemetryUpdated),
                ("NoticeRaised", fake.RaiseNoticeRaised),
                ("SettingsChanged", fake.RaiseSettingsChanged),
                ("StateChanged", fake.RaiseStateChanged),
                ("SessionActionRequested", fake.RaiseSessionActionRequested),
            })
            {
                tap.Mark();
                raise();
                var notification = await tap.NextReceivedAsync();
                fixtures.Add($"event-{name}{suffix}", Event(notification));
            }
        }

        // The objects with the most members that can be null, with every one of them set: nothing read as null that isn't.
        fake.Nulls = false;
        fake.Populated = true;
        var populated = new List<string>();
        async Task Populated(string name, Func<Task> call)
        {
            await Call(name + ".populated", call);
            populated.Add(name + ".populated");
        }
        await Populated("GetSnapshotAsync", () => app.GetSnapshotAsync());
        await Populated("SetSettingsAsync", () => app.SetSettingsAsync(FakeToolkitService.PopulatedSettings()));
        await Populated("ImportSettingsAsync", () => app.ImportSettingsAsync(FakeToolkitService.PopulatedSettings()));
        await Populated("RunRuleAsync", () => app.RunRuleAsync(FakeToolkitService.PopulatedRule()));
        foreach (var (name, raise) in new (string, Action)[]
        {
            ("TelemetryUpdated", fake.RaiseTelemetryUpdated),
            ("SettingsChanged", fake.RaiseSettingsChanged),
            ("StateChanged", fake.RaiseStateChanged),
        })
        {
            tap.Mark();
            raise();
            fixtures.Add($"event-{name}.populated", Event(await tap.NextReceivedAsync()));
            populated.Add($"event-{name}.populated");
        }
        fake.Populated = false;
        foreach (var name in populated)
        {
            // The arguments, the answer (a method without one answers null) and the event's payload.
            var fixture = JsonNode.Parse(fixtures[name])!;
            if (fixture["Notification"] is { } notification)
                AssertNoNulls(notification["Body"]!["params"], name);
            else
            {
                AssertNoNulls(fixture["Request"]!["Body"]!["params"], name + " params");
                if (fixture["Response"]!["Body"]!["result"] is { } result)
                    AssertNoNulls(result, name + " result");
            }
        }

        // What the service answers to what the app never sends: an unknown method, a wrong argument, a missing one. Sent
        // on a connection of their own, with no proxy reading the answers.
        var (rawEnd, rawServiceEnd) = FullDuplexStream.CreatePair();
        using var rawService = ToolkitPipe.CreateRpc(new MessageSizeLimitStream(rawServiceEnd, ToolkitPipe.MaxRequestBytes));
        rawService.AddLocalRpcTarget<IToolkitService>(fake, new JsonRpcTargetOptions { NotifyClientOfEvents = true, DisposeOnDisconnect = false });
        rawService.StartListening();
        var pending = new List<byte>();
        foreach (var (name, body) in new[]
        {
            ("error-UnknownMethod", """{"jsonrpc":"2.0","id":901,"method":"NoSuchMethodAsync","params":[]}"""),
            ("error-BadArgument", """{"jsonrpc":"2.0","id":902,"method":"SetPowerModeAsync","params":["Warp"]}"""),
            ("error-MissingArgument", """{"jsonrpc":"2.0","id":903,"method":"SetFanModeAsync","params":["Max"]}"""),
            ("error-TooManyArguments", """{"jsonrpc":"2.0","id":904,"method":"GetCoolBoostAsync","params":[true]}"""),
        })
        {
            var request = Frame(body);
            await rawEnd.WriteAsync(request);
            await rawEnd.FlushAsync();
            fixtures.Add(name, Exchange(Message.Parse(request), await ReadMessageAsync(rawEnd, pending)));
        }

        // The arguments the fake got are the ones sent: nothing lost on the way in.
        Assert.Contains(fake.Calls, c => c.Method == nameof(IToolkitService.SetFanModeAsync) && Equals(c.Arguments[0], FanMode.Curve) && Equals(c.Arguments[1], true));
        return fixtures;
    }

    /// <summary>The next whole message from <paramref name="stream"/>; <paramref name="pending"/> keeps what came after it.</summary>
    private static async Task<Message> ReadMessageAsync(Stream stream, List<byte> pending)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        while (true)
        {
            var messages = Message.ParseAll(pending.ToArray(), out var used);
            if (messages.Count > 0)
            {
                pending.RemoveRange(0, used);
                Assert.Single(messages);
                return messages[0];
            }
            var read = await stream.ReadAsync(buffer, timeout.Token);
            Assert.True(read > 0, "The service closed the connection.");
            pending.AddRange(buffer.AsSpan(0, read));
        }
    }

    private static byte[] Frame(string body) => Encoding.UTF8.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");

    private static string Exchange(Message request, Message response) => Document(new JsonObject
    {
        ["Request"] = request.ToJson(),
        ["Response"] = response.ToJson(),
    });

    private static string Event(Message notification) => Document(new JsonObject { ["Notification"] = notification.ToJson() });

    private static string Document(JsonNode node) => node.ToJsonString(Pretty).ReplaceLineEndings("\n") + "\n";

    /// <summary>One header-delimited message: its header names (the values say only the length) and its JSON body.</summary>
    private sealed record Message(IReadOnlyList<string> Headers, string Body)
    {
        public static Message Parse(byte[] data) => ParseAll(data, out _).Single();

        /// <summary>The whole messages in <paramref name="data"/>; <paramref name="used"/> is how many bytes they take.</summary>
        public static List<Message> ParseAll(ReadOnlySpan<byte> data, out int used)
        {
            var messages = new List<Message>();
            used = 0;
            while (true)
            {
                var rest = data[used..];
                var end = rest.IndexOf("\r\n\r\n"u8);
                if (end < 0)
                    return messages;
                var lines = Encoding.ASCII.GetString(rest[..end]).Split("\r\n");
                var length = int.Parse(lines.Single(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))[15..].Trim(),
                    System.Globalization.CultureInfo.InvariantCulture);
                if (rest.Length < end + 4 + length)
                    return messages;
                messages.Add(new Message([.. lines.Select(l => l[..l.IndexOf(':')])], Encoding.UTF8.GetString(rest.Slice(end + 4, length))));
                used += end + 4 + length;
            }
        }

        public JsonObject ToJson() => new()
        {
            ["Headers"] = new JsonArray([.. Headers.Select(h => (JsonNode)h)]),
            ["Body"] = JsonNode.Parse(Body),
        };
    }

    /// <summary>The app's end of the pipe, keeping what it sends and what it reads.</summary>
    private sealed class TapStream(Stream inner) : Stream
    {
        private readonly object _gate = new();
        private readonly MemoryStream _sent = new(), _received = new();
        private long _sentMark, _receivedMark;
        private readonly SemaphoreSlim _arrived = new(0);

        public void Mark()
        {
            lock (_gate)
            {
                _sentMark = _sent.Length;
                _receivedMark = _received.Length;
            }
        }

        /// <summary>The whole messages sent and read since <see cref="Mark"/>.</summary>
        public (List<Message> Sent, List<Message> Received) Messages()
        {
            lock (_gate)
                return (Since(_sent, ref _sentMark), Since(_received, ref _receivedMark));
        }

        /// <summary>Waits for the next whole message read since <see cref="Mark"/>.</summary>
        public async Task<Message> NextReceivedAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (true)
            {
                lock (_gate)
                {
                    var mark = _receivedMark;
                    var messages = Since(_received, ref mark);
                    if (messages.Count > 0)
                    {
                        Assert.Single(messages);
                        _receivedMark = mark;
                        return messages[0];
                    }
                }
                Assert.True(DateTime.UtcNow < deadline, "Nothing came from the service.");
                await _arrived.WaitAsync(TimeSpan.FromMilliseconds(100));
            }
        }

        private static List<Message> Since(MemoryStream stream, ref long mark)
        {
            var data = stream.GetBuffer().AsSpan((int)mark, (int)(stream.Length - mark));
            var messages = Message.ParseAll(data, out var used);
            mark += used;
            return messages;
        }

        public override int Read(byte[] buffer, int offset, int count) => Received(buffer.AsMemory(offset), inner.Read(buffer, offset, count));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            return Received(buffer, read);
        }

        private int Received(Memory<byte> buffer, int read)
        {
            lock (_gate)
                _received.Write(buffer.Span[..read]);
            _arrived.Release();
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate)
                _sent.Write(buffer, offset, count);
            inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate)
                _sent.Write(buffer.Span);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // --- the settings file ------------------------------------------------------------------

    /// <summary>
    /// Settings files as the service writes them (<see cref="SettingsStore{T}.Save"/>'s JSON, byte for byte), and files it
    /// reads with what <see cref="MachineSettings.LoadFixes"/> makes of them: older versions, and values no version writes.
    /// </summary>
    private static SortedDictionary<string, string> RecordSettings()
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["written-defaults.json"] = Write(FakeToolkitService.DefaultSettings()),
            ["written-full.json"] = Write(FakeToolkitService.Settings()),
            ["written-populated.json"] = Write(FakeToolkitService.PopulatedSettings()),
        };
        AssertNoNulls(JsonNode.Parse(files["written-populated.json"])!, "written-populated.json");
        var cases = new JsonArray();
        foreach (var (name, input) in SettingsInputs)
        {
            var settings = JsonSerializer.Deserialize<MachineSettings>(input, SettingsJson.Options)!;
            var migrated = MachineSettings.LoadFixes(settings);
            files[$"read-{name}.json"] = input.ReplaceLineEndings("\n") + "\n";
            var loaded = NewId().Replace(Write(settings), m => input.Contains(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase) ? m.Value : "\"(new)\"");
            files[$"read-{name}.loaded.json"] = loaded;
            cases.Add(new JsonObject { ["Input"] = $"read-{name}.json", ["Loaded"] = $"read-{name}.loaded.json", ["Migrated"] = migrated });
        }
        files["cases.json"] = Document(cases);
        return files;

        static string Write(MachineSettings settings) => JsonSerializer.Serialize(settings, SettingsJson.Options);
    }

    private static IEnumerable<(string Name, string Json)> SettingsInputs =>
    [
        // 1.0's rules as shipped, both enabled, before version 2 fixed "Plugged in" (issue #1).
        ("v1-enabled", """
        {
          "SettingsVersion": 1,
          "Automation": [
            { "Id": "0a11ce00-1234-5678-9abc-def012345600", "Enabled": true, "Name": "Plugged in", "Trigger": "AcConnected", "PowerMode": "Balanced" },
            { "Id": "0a11ce01-1234-5678-9abc-def012345601", "Enabled": true, "Name": "On battery", "Trigger": "AcDisconnected", "PowerMode": "Quiet", "RefreshRate": 60 }
          ]
        }
        """),
        // Both disabled: "Plugged in" takes the new default, as a rule lowers the rate.
        ("v1-disabled", """
        {
          "Automation": [
            { "Id": "0a11ce00-1234-5678-9abc-def012345600", "Enabled": false, "Name": "Plugged in", "Trigger": "AcConnected" },
            { "Id": "0a11ce01-1234-5678-9abc-def012345601", "Enabled": false, "Name": "On battery", "Trigger": "AcDisconnected", "RefreshRate": -1 }
          ]
        }
        """),
        // "Plugged in" enabled but nothing enabled lowers the rate: left alone.
        ("v1-untouched", """
        {
          "SettingsVersion": 0,
          "Automation": [
            { "Id": "0a11ce00-1234-5678-9abc-def012345600", "Enabled": true, "Name": "Plugged in", "Trigger": "AcConnected" },
            { "Id": "0a11ce01-1234-5678-9abc-def012345601", "Enabled": false, "Name": "On battery", "Trigger": "AcDisconnected", "RefreshRate": 60 }
          ]
        }
        """),
        // Values out of range, unknown numbers for names, nulls in lists, a member no version writes.
        ("odd-values", """
        {
          "PowerMode": 7,
          "PowerPlanForMode": { "Turbo": "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "Quiet": "00000000-0000-0000-0000-000000000000" },
          "Fans": {
            "Mode": 99,
            "CpuBoost": 150,
            "GpuBoost": -5,
            "CpuCurve": [ null, { "Temperature": 120, "Boost": 50 }, { "Temperature": 10, "Boost": -3 }, { "Temperature": 60, "Boost": 20 } ],
            "GpuCurve": [ { "Temperature": 50, "Boost": 10 } ],
            "AntiThrottleCpuTemperature": 200,
            "AntiThrottleGpuTemperature": 10
          },
          "Keyboard": {
            "ActivePreset": 9,
            "Presets": [
              { "Effect": 42, "Speed": 0, "Brightness": 300, "Direction": 7, "Color": "red", "ZoneColors": [ "#12345", "#abcdef", null ] },
              null,
              { "Effect": "wave", "Speed": 12, "Brightness": -1, "Direction": "left", "Color": "#00ff88", "ZoneColors": null }
            ]
          },
          "GpuOverclock": { "Enabled": true, "Modes": { "Turbo": { "CoreMhz": 100, "MemoryMhz": 200 }, "Quiet": null }, "Limits": null },
          "ModeKeyCycle": [ "Turbo", 3, "quiet", "Turbo" ],
          "Automation": [
            null,
            { "Name": "Unknown trigger", "Trigger": 42 },
            { "Name": "Keep me", "Trigger": "AppStarted", "Processes": [ "", "  ", "game.exe", null ], "PowerMode": 2, "FanMode": 9, "KeyboardPreset": 5, "RefreshRate": -2 },
            { "Name": "Highest", "Trigger": 1, "KeyboardPreset": 4, "RefreshRate": 1000 }
          ],
          "SettingsVersion": 3,
          "NotASetting": { "Kept": false }
        }
        """),
        // Parts written as null: each gets its default (the rules: none).
        ("nulls", """
        {
          "PowerPlanForMode": null,
          "Fans": null,
          "Keyboard": null,
          "GpuOverclock": null,
          "ModeKeyCycle": null,
          "Automation": null,
          "SettingsVersion": 3
        }
        """),
        // A name too long for the Actions page, and too many apps.
        ("long-texts", $$"""
        {
          "Automation": [ { "Id": "0a11ce00-1234-5678-9abc-def012345600", "Name": "{{new string('n', 300)}}", "Trigger": "AppClosed", "Processes": [ {{string.Join(", ", Enumerable.Range(0, 55).Select(i => i == 0 ? $"\"{new string('p', 270)}.exe\"" : $"\"app{i}.exe\""))}} ] } ],
          "SettingsVersion": 3
        }
        """),
        // A version 1 file with no rule list: LoadFixes threw on it, and the service didn't start (fixed in c941232).
        ("v1-no-rules", """
        {
          "SettingsVersion": 1,
          "Automation": null
        }
        """),
        // A version 1 file with a null rule: dropped, and the rest migrated.
        ("v1-null-rule", """
        {
          "SettingsVersion": 1,
          "Automation": [
            null,
            { "Id": "0a11ce01-1234-5678-9abc-def012345601", "Enabled": true, "Name": "On battery", "Trigger": "AcDisconnected", "RefreshRate": 60 }
          ]
        }
        """),
        // Nothing at all.
        ("empty", "{}"),
        // Members written twice (no version does): the last one counts, at every level, in a map too.
        ("duplicates", """
        {
          "PowerMode": "Quiet",
          "PowerPlanForMode": { "Turbo": "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "Turbo": "a1841308-3541-4fab-bc81-f71556f20b4a" },
          "Fans": { "CpuBoost": 10, "Mode": "Max", "CpuBoost": 30 },
          "Automation": [ { "Id": "0a11ce00-1234-5678-9abc-def012345600", "Name": "First", "Trigger": "Resume", "Name": "Second" } ],
          "Automation": [ { "Id": "0a11ce01-1234-5678-9abc-def012345601", "Name": "Kept", "Trigger": "Startup", "RefreshRate": 60 } ],
          "SettingsVersion": 3,
          "PowerMode": "Turbo"
        }
        """),
    ];

    /// <summary>No member anywhere in <paramref name="node"/> is null.</summary>
    private static void AssertNoNulls(JsonNode? node, string path)
    {
        switch (node)
        {
            case null:
                Assert.Fail($"{path} is null");
                break;
            case JsonObject members:
                foreach (var (name, value) in members)
                    AssertNoNulls(value, $"{path}.{name}");
                break;
            case JsonArray items:
                for (var i = 0; i < items.Count; i++)
                    AssertNoNulls(items[i], $"{path}[{i}]");
                break;
        }
    }

    // --- the fixture folder -------------------------------------------------------------------

    private static string FixtureRoot
    {
        get
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "AcerToolkit.sln")))
                folder = folder.Parent;
            Assert.NotNull(folder);
            return Path.Combine(folder.FullName, "rust", "crates", "acertoolkit-contract", "tests", "fixtures");
        }
    }

    /// <summary>Writes the fixtures when recording; otherwise the folder must hold exactly them.</summary>
    private static void Check(string folder, IDictionary<string, string> files)
    {
        if (Recording)
        {
            Directory.CreateDirectory(folder);
            foreach (var stale in Directory.GetFiles(folder).Where(f => !files.ContainsKey(Path.GetFileName(f))))
                File.Delete(stale);
            foreach (var (name, text) in files)
                File.WriteAllText(Path.Combine(folder, name), text, new UTF8Encoding(false));
            return;
        }
        Assert.Equal(files.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var (name, text) in files)
            Assert.Equal(WithoutOffsets(text), WithoutOffsets(File.ReadAllText(Path.Combine(folder, name))));
    }

    /// <summary>
    /// A GUID in quotes. In a loaded file, one its input doesn't have was made by the defaults (a rule's id) and differs
    /// each time: the fixture has <c>"(new)"</c> in its place.
    /// </summary>
    [GeneratedRegex("\"([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\"")]
    private static partial Regex NewId();

    /// <summary>The service writes local times with this PC's UTC offset, which differs from the recording PC's.</summary>
    private static string WithoutOffsets(string text) => LocalTime().Replace(text, "$1\"");

    [GeneratedRegex(@"(""\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?)(?:[+-]\d\d:\d\d|Z)""")]
    private static partial Regex LocalTime();
}

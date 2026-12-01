using System.Collections.Concurrent;
using System.Text.Json;
using static Shellbridge.Errors;
using static Shellbridge.RequestFields;

namespace Shellbridge;

/// <summary>
/// The live view and live control for the relay's admin panel. stream_start runs <see cref="LiveStream"/> on a
/// thread of its own (or changes its settings), each frame going out once the relay acknowledged the one before
/// (frame_ack); stream_rate, stream_refresh and stream_stop steer it. control batches are applied in order on a
/// thread of their own, only while the live view runs, since their positions are fractions of its frame. While the
/// helper controls, the clipboard's text goes both ways, the last copy winning: their paste lands on it before the keys
/// that paste it, unless something was copied here since they last heard, and every copy here goes to them (clipboard),
/// with its text if it is text.
/// </summary>
sealed class LiveViewRequests(RelayConnection relay, SessionState state, FileRequests files)
{
    // Live view: frames go out while the relay's admin panel watches (LiveStream, on its own thread), one at a time.
    readonly object streamGate = new();
    readonly SemaphoreSlim frameAck = new(0, 1);
    CancellationTokenSource? streamCts;
    LiveStream? liveStream;
    StreamSettings streamSettings = new(0, 1280, 20, 1_500_000, false, 1_500_000);
    // Live control from the admin panel: positions arrive as fractions of the live view's frame, this region.
    volatile ScreenRegion? streamRegion;
    volatile bool controlling;
    bool controlBlockedReported;
    TextFocusWatch? textFocus; // while a phone controls: whether a text field has focus, for its keyboard
    // Control runs on a thread of its own, in order: typing from a phone is paced, which must not hold up the frames.
    readonly BlockingCollection<JsonElement> controlQueue = new();
    Thread? controlThread;

    public async Task StartAsync(string id, JsonElement m)
    {
        var startBitrate = Math.Clamp(Int(m, "bitrate") ?? 1_500_000, LiveStream.MinBitrate, 20_000_000);
        StartStream(new StreamSettings(
            Math.Clamp(Int(m, "monitor") ?? 0, -1, 15),
            Math.Clamp(Int(m, "maxWidth") ?? 1280, 320, ScreenCapture.MaxImageWidth),
            Math.Clamp(Int(m, "fps") ?? 20, 1, 60),
            startBitrate,
            m.TryGetProperty("auto", out var auto) && auto.ValueKind == JsonValueKind.True,
            Math.Clamp(Int(m, "maxBitrate") ?? startBitrate, startBitrate, 20_000_000)));
        var monitors = ScreenCapture.Monitors();
        await relay.TrySend(w =>
        {
            w.WriteString("t", "stream_started");
            w.WriteString("id", id);
            w.WriteStartArray("monitors");
            foreach (var mon in monitors)
            {
                w.WriteStartObject();
                w.WriteNumber("x", mon.X);
                w.WriteNumber("y", mon.Y);
                w.WriteNumber("width", mon.Width);
                w.WriteNumber("height", mon.Height);
                w.WriteBoolean("primary", mon.Primary);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    public void Refresh() => liveStream?.Refresh(); // a viewer joined or fell behind: the next frame gives the whole picture

    public void SetRate(JsonElement m) => liveStream?.SetRate(Math.Clamp(Int(m, "bitrate") ?? 0, 0, 20_000_000)); // Auto: what the viewers can take

    public async Task StopAsync(string id)
    {
        StopStream("Your helper stopped watching your screen");
        await relay.TrySend(w =>
        {
            w.WriteString("t", "stream_stopped");
            w.WriteString("id", id);
        });
    }

    /// <summary>A control batch goes to the control thread (started on first use), which applies the batches in order.</summary>
    public void QueueControl(JsonElement m)
    {
        if (controlThread is null)
        {
            controlThread = new Thread(RunControl) { IsBackground = true, Name = "live control" };
            controlThread.Start();
        }
        controlQueue.Add(m.Clone());
    }

    /// <summary>frame_ack: the relay has passed on the last frame, so the next may go.</summary>
    public void ReleaseAck()
    {
        try
        {
            frameAck.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    /// <summary>Starts sending frames, or changes the settings of the frames being sent.</summary>
    void StartStream(StreamSettings settings)
    {
        lock (streamGate)
        {
            streamSettings = settings;
            if (streamCts is not null) return; // the loop picks up the new settings
            streamCts = new CancellationTokenSource();
            var token = streamCts.Token;
            Ui.Activity("Your helper is watching your screen live", "");
            Ui.Status(UiState.Ok, "Your helper is watching your screen");
            var stream = liveStream = new LiveStream(() => streamSettings, SendFrame, WaitForAck, StreamBlocked, r => streamRegion = r);
            new Thread(() => RunStream(stream, token)) { IsBackground = true, Name = "live view" }.Start();
        }
    }

    void RunStream(LiveStream stream, CancellationToken token)
    {
        try
        {
            stream.Run(token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            if (!state.Ended && !token.IsCancellationRequested) Ui.Activity("The live view stopped: " + Describe(e), "error");
            lock (streamGate)
            {
                if (streamCts?.Token == token)
                {
                    streamCts = null;
                    liveStream = null;
                }
            }
        }
    }

    void SendFrame(byte[] message)
    {
        while (frameAck.Wait(0)) { } // a late ack from before
        relay.SendBinary(message).GetAwaiter().GetResult();
    }

    bool WaitForAck(CancellationToken token)
    {
        try
        {
            return frameAck.Wait(TimeSpan.FromSeconds(10), token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    void ReportTextFocus(bool editable) => relay.TrySend(m =>
    {
        m.WriteString("t", "text_focus");
        m.WriteBoolean("editable", editable);
    }).GetAwaiter().GetResult();

    void StreamBlocked(string? error) => relay.TrySend(m =>
    {
        m.WriteString("t", "stream_status");
        m.WriteString("state", error is null ? "on" : "blocked");
        if (error is not null) m.WriteString("error", error);
    }).GetAwaiter().GetResult();

    /// <summary>Stops the frames; <paramref name="activity"/> says so in the window (null when the session or connection ends anyway).</summary>
    public void StopStream(string? activity)
    {
        CancellationTokenSource? c;
        lock (streamGate)
        {
            c = streamCts;
            streamCts = null;
            liveStream = null;
        }
        if (c is null) return;
        c.Cancel();
        streamRegion = null; // no live view, no control
        textFocus?.Stop();
        Clipboard.Watch(null);
        var wasControlling = controlling;
        controlling = false;
        if (activity is not null && !state.Ended)
        {
            if (wasControlling) Ui.Activity("Your helper released control of the mouse and keyboard", "");
            Ui.Activity(activity, "");
            Ui.Status(UiState.Ok, "Your helper is connected");
        }
    }

    void RunControl()
    {
        foreach (var m in controlQueue.GetConsumingEnumerable())
        {
            try
            {
                Control(m);
            }
            catch (Exception e)
            {
                if (!state.Ended) Ui.Activity("Your helper's input failed: " + Describe(e), "error");
            }
        }
    }

    /// <summary>
    /// Live control from the admin panel: a batch of mouse and keyboard events, sent at once, and text typed on a
    /// phone, a character at a time. Only while the live view runs (positions are fractions of its frame). Not
    /// listed one by one: the window says that the helper has control, and when they release it.
    /// </summary>
    void Control(JsonElement m)
    {
        if (m.TryGetProperty("end", out var end) && end.ValueKind == JsonValueKind.True)
        {
            textFocus?.Stop();
            Clipboard.Watch(null);
            if (!controlling) return;
            controlling = false;
            Ui.Activity("Your helper released control of the mouse and keyboard", "");
            Ui.Status(UiState.Ok, streamCts is not null ? "Your helper is watching your screen" : "Your helper is connected");
            return;
        }
        var region = streamRegion;
        if (region is null || !m.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) return;
        if (!controlling)
        {
            controlling = true;
            controlBlockedReported = false;
            Clipboard.Watch(SendCopied);
            Ui.Activity("Your helper took control of the mouse and keyboard", "");
            Ui.Status(UiState.Ok, "Your helper is controlling this PC");
        }
        // A phone controlling asks whether a text field has focus, to open its keyboard.
        if (m.TryGetProperty("textFocus", out var tf) && tf.ValueKind == JsonValueKind.True) (textFocus ??= new TextFocusWatch(ReportTextFocus)).Start();
        else textFocus?.Stop();
        if (UserSession.Helper)
        {
            try
            {
                Desktop.EnsureInteractive(); // onto the desktop showing: the sign-in, lock or UAC screen too
            }
            catch (InvalidOperationException)
            {
                // Flush reports it
            }
        }
        var inputs = new List<Win32.INPUT>();
        var sent = true;
        void Flush()
        {
            if (inputs.Count > 0) sent &= InputSim.SendLive(inputs);
            inputs.Clear();
        }
        var sas = false;
        foreach (var e in events.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var kind = e.TryGetProperty("k", out var k) ? k.GetString() : null;
            switch (kind)
            {
                case "move" when Fraction(e, "x") is { } fx && Fraction(e, "y") is { } fy:
                    inputs.Add(InputSim.LiveMove(region.X + (int)Math.Round(fx * (region.Width - 1)), region.Y + (int)Math.Round(fy * (region.Height - 1))));
                    break;
                case "down" or "up":
                    inputs.Add(InputSim.LiveButton(Math.Clamp(Int(e, "b") ?? 0, 0, 2), kind == "up"));
                    break;
                case "wheel" when Int(e, "d") is int delta:
                    inputs.Add(InputSim.LiveWheel(Math.Clamp(delta, -2400, 2400), e.TryGetProperty("h", out var h) && h.ValueKind == JsonValueKind.True));
                    break;
                case "key" when Int(e, "s") is int scan && scan is > 0 and < 0x80:
                    inputs.Add(InputSim.LiveKey(scan, e.TryGetProperty("e", out var x) && x.ValueKind == JsonValueKind.True,
                        e.TryGetProperty("up", out var up) && up.ValueKind == JsonValueKind.True));
                    break;
                case "text" when e.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.String:
                    Flush(); // what came before goes first
                    sent &= InputSim.SendLiveText(v.GetString()!); // typed on a phone
                    break;
                case "clip" when e.TryGetProperty("v", out var clip) && clip.ValueKind == JsonValueKind.String:
                    Flush(); // what came before goes first
                    Paste(clip.GetString()!, e.TryGetProperty("seq", out var seq) && seq.TryGetUInt32(out var known) ? known : null); // then the keys that paste it
                    break;
                case "sas":
                    sas = true;
                    break;
            }
        }
        if (sas)
        {
            // Only the service may send Ctrl+Alt+Del (Windows' rule).
            if (UserSession.Helper && ServiceHost.SignalSas()) Ui.Activity("Your helper pressed Ctrl+Alt+Del", "");
            else Ui.Activity("Your helper tried Ctrl+Alt+Del, which needs Start with Windows", "blocked");
        }
        Flush();
        if (!sent && !controlBlockedReported)
        {
            controlBlockedReported = true;
            Ui.Activity("Windows blocked your helper's input (a window running as administrator, or a secure screen)", "blocked");
        }
    }

    /// <summary>
    /// The helper's paste: their clipboard's text onto this PC's, before the keys that paste it; unless something was
    /// copied here after the last copy they heard of (<paramref name="known"/>), which is then what the keys paste.
    /// </summary>
    static void Paste(string text, uint? known)
    {
        if (text.Length is 0 or > Clipboard.MaxText || Clipboard.ChangedSince(known)) return;
        if (Clipboard.Set(text)) Ui.Activity($"Your helper pasted text from their clipboard ({text.Length:N0} characters)", "");
        else Ui.Activity("Your helper's paste did not reach the clipboard: another program kept it busy", "error");
    }

    /// <summary>
    /// A copy on this PC while the helper controls: they hear of every one (so their next paste leaves it be), and get
    /// its text, if it is text, for their own clipboard, or the names and sizes of the files copied in Explorer, which
    /// they may then download (<see cref="FileRequests"/>).
    /// </summary>
    void SendCopied(uint seq, string? text, IReadOnlyList<string>? paths)
    {
        if (!controlling || state.Ended) return;
        if (text is { Length: > Clipboard.MaxText })
        {
            Ui.Activity($"Text copied here was not sent to your helper: too long ({text.Length:N0} characters)", "skipped");
            text = null;
        }
        files.Offer(seq, paths);
        var (copied, folders) = paths is null ? ([], 0) : FileRequests.ListCopy(paths);
        relay.TrySend(m =>
        {
            m.WriteString("t", "clipboard");
            m.WriteNumber("seq", seq);
            if (text is not null) m.WriteString("text", text);
            if (paths is null) return;
            m.WriteStartArray("files");
            foreach (var (name, size) in copied.Take(200))
            {
                m.WriteStartObject();
                m.WriteString("name", name);
                m.WriteNumber("size", size);
                m.WriteEndObject();
            }
            m.WriteEndArray();
            m.WriteNumber("folders", folders);
        }).GetAwaiter().GetResult();
        if (text is not null) Ui.Activity($"Text copied here went to your helper ({text.Length:N0} characters)", "");
    }

    static double? Fraction(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? Math.Clamp(d, 0, 1) : null;
}

using System.Text.Json;
using static Shellbridge.RequestFields;

namespace Shellbridge;

/// <summary>
/// The helper's screenshots and mouse and keyboard input (screenshot, input). Each runs on a thread of its own,
/// one at a time under the screen lock, independent of commands; the live view takes no lock.
/// </summary>
sealed class ScreenRequests(RelayConnection relay, SessionState state)
{
    readonly SemaphoreSlim screenLock = new(1, 1);

    /// <summary>Whether a screenshot or input runs now, which counts as activity for the idle end.</summary>
    public bool Busy => screenLock.CurrentCount == 0;

    public void Screenshot(string id, JsonElement m)
    {
        var req = CaptureArea(m);
        _ = Task.Run(() => ScreenshotAsync(id, req));
    }

    public void Input(string id, JsonElement m)
    {
        var action = m.Clone();
        _ = Task.Run(() => InputAsync(id, action));
    }

    /// <summary>What to capture, from a screenshot request or input's screenshot field.</summary>
    static CaptureRequest CaptureArea(JsonElement m) =>
        new(Int(m, "monitor"), Int(m, "x"), Int(m, "y"), Int(m, "width"), Int(m, "height"), Int(m, "maxWidth") ?? 1280);

    async Task ScreenshotAsync(string id, CaptureRequest req)
    {
        await screenLock.WaitAsync();
        try
        {
            var shot = ScreenCapture.Capture(req);
            Ui.Activity("Viewed the screen", $"{shot.ImageWidth}×{shot.ImageHeight}");
            await relay.TrySend(w =>
            {
                w.WriteString("t", "shot");
                w.WriteString("id", id);
                w.WriteBoolean("ok", true);
                WriteShot(w, shot);
            });
        }
        catch (Exception e)
        {
            Ui.Activity("Tried to view the screen", "failed");
            await relay.TrySend(w =>
            {
                w.WriteString("t", "shot");
                w.WriteString("id", id);
                w.WriteBoolean("ok", false);
                w.WriteString("error", e.Message);
            });
        }
        finally
        {
            screenLock.Release();
            state.Touch();
        }
    }

    static void WriteShot(Utf8JsonWriter w, Screenshot shot)
    {
        w.WriteBase64String("png", shot.Png);
        w.WriteNumber("x", shot.X);
        w.WriteNumber("y", shot.Y);
        w.WriteNumber("width", shot.Width);
        w.WriteNumber("height", shot.Height);
        w.WriteNumber("imageWidth", shot.ImageWidth);
        w.WriteNumber("imageHeight", shot.ImageHeight);
        w.WriteStartObject("cursor");
        w.WriteNumber("x", shot.CursorX);
        w.WriteNumber("y", shot.CursorY);
        w.WriteEndObject();
        w.WriteStartArray("monitors");
        foreach (var mon in shot.Monitors)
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
    }

    /// <summary>
    /// A batch of mouse and keyboard actions, run in order, then optionally a screenshot of
    /// the result: a whole act-and-look step in one round trip. Stops at the first failing
    /// action; the screenshot is still taken, so the helper sees what happened.
    /// </summary>
    async Task InputAsync(string id, JsonElement m)
    {
        await screenLock.WaitAsync();
        string? error = null, shotError = null;
        var done = 0;
        Screenshot? shot = null;
        try
        {
            try
            {
                if (!m.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array || actions.GetArrayLength() == 0)
                    throw new ArgumentException("actions is required");
                foreach (var action in actions.EnumerateArray())
                {
                    RunAction(action);
                    done++;
                }
            }
            catch (Exception e)
            {
                error = $"action {done + 1}: {e.Message}";
                Ui.Activity($"An action failed: {e.Message}", "failed");
            }

            if (m.TryGetProperty("screenshot", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                try
                {
                    Thread.Sleep(Math.Clamp(Int(s, "settleMs") ?? 300, 0, 5000)); // let the screen repaint
                    shot = ScreenCapture.Capture(CaptureArea(s));
                    Ui.Activity("Viewed the screen", $"{shot.ImageWidth}×{shot.ImageHeight}");
                }
                catch (Exception e)
                {
                    shotError = e.Message;
                }
            }
        }
        finally
        {
            screenLock.Release();
            state.Touch();
        }
        await relay.TrySend(w =>
        {
            w.WriteString("t", "input_done");
            w.WriteString("id", id);
            w.WriteBoolean("ok", error is null);
            w.WriteNumber("done", done);
            if (error is not null) w.WriteString("error", error);
            if (shotError is not null) w.WriteString("shotError", shotError);
            if (shot is not null)
            {
                w.WriteStartObject("shot");
                WriteShot(w, shot);
                w.WriteEndObject();
            }
        });
    }

    static void RunAction(JsonElement m)
    {
        var action = m.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        int X() => Int(m, "x") ?? throw new ArgumentException("x is required");
        int Y() => Int(m, "y") ?? throw new ArgumentException("y is required");
        var button = m.TryGetProperty("button", out var b) ? b.GetString() ?? "left" : "left";
        switch (action)
        {
            case "click":
                var count = Int(m, "count") ?? 1;
                InputSim.Click(X(), Y(), button, count);
                Ui.Activity($"{(count == 2 ? "Double-clicked" : button == "right" ? "Right-clicked" : "Clicked")} at {X()}, {Y()}", "done");
                break;
            case "move":
                InputSim.Move(X(), Y());
                Ui.Activity($"Moved the mouse to {X()}, {Y()}", "done");
                break;
            case "drag":
                // A path through two or more points: the button stays down from the first to the last.
                if (!m.TryGetProperty("points", out var pts) || pts.ValueKind != JsonValueKind.Array || pts.GetArrayLength() < 2)
                    throw new ArgumentException("drag needs points: at least two [x, y] pairs");
                var path = pts.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 2 && p[0].TryGetInt32(out var px) && p[1].TryGetInt32(out var py)
                    ? (px, py) : throw new ArgumentException("each point is an [x, y] pair of integers")).ToList();
                InputSim.DragPath(path, button);
                Ui.Activity(path.Count == 2
                    ? $"Dragged from {path[0].px}, {path[0].py} to {path[1].px}, {path[1].py}"
                    : $"Dragged through {path.Count} points from {path[0].px}, {path[0].py}", "done");
                break;
            case "scroll":
                var amount = Int(m, "amount") ?? -3;
                var horizontal = m.TryGetProperty("horizontal", out var hz) && hz.ValueKind == JsonValueKind.True;
                InputSim.Scroll(X(), Y(), amount, horizontal);
                Ui.Activity($"Scrolled {(horizontal ? (amount > 0 ? "right" : "left") : (amount > 0 ? "up" : "down"))} at {X()}, {Y()}", "done");
                break;
            case "type":
                var text = m.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                InputSim.Type(text);
                Ui.Activity($"Typed \"{(text.Length > 60 ? text[..59] + "…" : text)}\"", "done");
                break;
            case "key":
                var keys = m.TryGetProperty("keys", out var k) ? k.GetString() ?? "" : "";
                Ui.Activity($"Pressed {InputSim.Keys(keys)}", "done");
                break;
            case "wait":
                Thread.Sleep(Math.Clamp(Int(m, "ms") ?? 500, 0, 10_000));
                break;
            default:
                throw new ArgumentException($"unknown input action '{action}'");
        }
    }
}

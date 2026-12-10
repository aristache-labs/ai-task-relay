using System.Text.Json;
using System.Runtime.InteropServices;
using System.ComponentModel;

namespace AiTaskRelay.Harness;

internal static class ClaudeStdioFixture
{
    internal static async Task<int> RunAsync(string scenario)
    {
        var initialize = await Read();
        Require(initialize.GetProperty("request").GetProperty("subtype").GetString() == "initialize");
        await Reply(initialize.GetProperty("request_id").GetString()!, new { });
        var user = await Read();
        Require(user.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString() == "Continue the fixture.");
        await Write(new { type = "system", subtype = "init", session_id = "fixture", model = "fixture-model", capabilities = new[] { "interrupt_receipt_v1" } });

        if (scenario == "disconnect")
            return 0;
        if (scenario is "disconnect-pending" or "disconnect-after-approval")
        {
            var root = Directory.GetCurrentDirectory();
            // Descendants must not retain the fake server's transport handles.
            foreach (var stream in new[] { -10, -11, -12 })
            {
                if (!SetHandleInformation(GetStdHandle(stream), 1, 0))
                    throw new Win32Exception();
            }
            using var child = ContainmentFixture.Start("child", root, isolateStdio: true);
            File.AppendAllText(Path.Combine(root, "tracked.txt"), "uncommitted Claude fixture edit\n");
            await Write(new { type = "control_request", request_id = "abandoned", request = new
            {
                subtype = "can_use_tool", tool_name = "Bash", input = new { fixture = "pending" },
            } });
            if (scenario == "disconnect-after-approval")
            {
                var response = (await Read()).GetProperty("response");
                Require(response.GetProperty("request_id").GetString() == "abandoned");
                Require(response.GetProperty("response").GetProperty("behavior").GetString() == "allow");
            }
            else
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!File.Exists(Path.Combine(root, "disconnect.now")))
                    await Task.Delay(25, timeout.Token);
            }
            return 0;
        }
        if (scenario is "quota" or "rate-limit" or "overloaded")
        {
            if (scenario == "overloaded")
                await Write(new { type = "system", subtype = "api_retry", session_id = "fixture", error = "overloaded" });
            else
            {
                var rateLimit = new Dictionary<string, string> { ["status"] = "rejected" };
                if (scenario == "quota")
                    rateLimit["errorCode"] = "credits_required";
                await Write(new { type = "rate_limit_event", session_id = "fixture", rate_limit_info = rateLimit });
            }
            await Finish(success: false);
            return 0;
        }

        await Write(new { type = "stream_event", session_id = "fixture", @event = new
        {
            type = "content_block_delta", delta = new { type = "text_delta", text = "fixture streaming" },
        } });
        if (scenario == "success")
        {
            await Finish(success: true);
            return 0;
        }

        if (scenario is "cancel" or "cancel-unrelated" or "cancel-stale" or "cancel-race")
        {
            await CancelScenario(scenario);
            await Finish(success: true);
            return 0;
        }

        await Approval("deny-id", "Edit", "deny");
        await Approval("allow-id", "Bash", "allow");
        await Write(new { type = "stream_event", session_id = "fixture", @event = new
        {
            type = "content_block_delta", delta = new { type = "text_delta", text = "fixture approved" },
        } });
        var interrupt = await Read();
        Require(interrupt.GetProperty("request").GetProperty("subtype").GetString() == "interrupt");
        await Reply(interrupt.GetProperty("request_id").GetString()!, new { });
        await Finish(success: false);
        return 0;
    }

    // Simulated protocol only: the control_cancel_request frame shape is modelled, not observed from the real CLI.
    private static async Task CancelScenario(string scenario)
    {
        if (scenario == "cancel")
        {
            await Request("cancelled", "Bash");
            await Write(new { type = "control_cancel_request", request_id = "cancelled" });
            // The host decides late. A stray reply for "cancelled" would arrive before the reply for "fresh" and fail Approval.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "decided.now")))
                await Task.Delay(25, timeout.Token);
            await Approval("fresh", "Bash", "allow");
            await Delta("after cancel");
        }
        else if (scenario == "cancel-race")
        {
            var root = Directory.GetCurrentDirectory();
            await Request("raced", "Bash");
            await WaitForFile(Path.Combine(root, "arm.now"));
            await Write(new { type = "control_cancel_request", request_id = "raced" });
            File.WriteAllText(Path.Combine(root, "cancel.sent"), "");
            await WaitForFile(Path.Combine(root, "decided.now"));
            // The next response must be for "fresh"; any reply for "raced" fails the request_id check.
            await Approval("fresh", "Bash", "allow");
        }
        else if (scenario == "cancel-unrelated")
        {
            await Request("keep", "Bash");
            await Write(new { type = "control_cancel_request", request_id = "other" });
            await Delta("after unrelated cancel");
            var response = (await Read()).GetProperty("response");
            Require(response.GetProperty("request_id").GetString() == "keep");
            Require(response.GetProperty("response").GetProperty("behavior").GetString() == "allow");
        }
        else
        {
            await Approval("first", "Bash", "allow");
            await Write(new { type = "control_cancel_request", request_id = "first" });
            await Approval("second", "Bash", "allow");
        }
    }

    private static async Task WaitForFile(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!File.Exists(path))
            await Task.Delay(25, timeout.Token);
    }

    private static Task Request(string id, string tool) => Write(new { type = "control_request", request_id = id, request = new
    {
        subtype = "can_use_tool", tool_name = tool, input = new { fixture = "unchanged" },
    } });

    private static Task Delta(string text) => Write(new { type = "stream_event", session_id = "fixture", @event = new
    {
        type = "content_block_delta", delta = new { type = "text_delta", text },
    } });

    private static async Task Approval(string id, string tool, string expected)
    {
        await Write(new { type = "control_request", request_id = id, request = new
        {
            subtype = "can_use_tool", tool_name = tool, input = new { fixture = "unchanged" },
        } });
        var response = (await Read()).GetProperty("response");
        Require(response.GetProperty("request_id").GetString() == id);
        var decision = response.GetProperty("response");
        Require(decision.GetProperty("behavior").GetString() == expected);
        if (expected == "allow")
            Require(decision.GetProperty("updatedInput").GetProperty("fixture").GetString() == "unchanged");
    }

    private static Task Reply(string id, object result) =>
        Write(new { type = "control_response", response = new { subtype = "success", request_id = id, response = result } });

    private static Task Finish(bool success) => Write(new
    {
        type = "result", subtype = success ? "success" : "error_during_execution", session_id = "fixture", is_error = !success,
    });

    private static async Task<JsonElement> Read()
    {
        using var document = JsonDocument.Parse(await Console.In.ReadLineAsync() ?? throw new EndOfStreamException());
        return document.RootElement.Clone();
    }

    private static Task Write(object frame) => Console.Out.WriteLineAsync(JsonSerializer.Serialize(frame));

    private static void Require(bool expected)
    {
        if (!expected)
            throw new InvalidOperationException("Unexpected Claude fixture frame.");
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int stream);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
}

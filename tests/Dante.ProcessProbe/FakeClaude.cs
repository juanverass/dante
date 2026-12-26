using System.Text.Json.Nodes;

namespace Dante.ProcessProbe;

// Simulated `claude --print` stream-json session, shaped like the messages captured from Claude Code 2.1.284.
// Each user message picks a scenario by its text: pong, write, ask, slow, fail, garbage, crash or model. get_usage
// answers the quota query (#117) without a turn.
internal static class FakeClaude
{
    public static int Run(string[] args)
    {
        var sessionId = ValueAfter(args, "--session-id") ?? "no-session-id";
        var mode = ValueAfter(args, "--permission-mode") ?? "manual";
        var turns = 0;
        string? waitingFor = null;
        // An explicit limit signal already sent in the active turn; the interrupt ends it with the failed result that repeats
        // the refusal (#403).
        var limitSignaled = false;
        void RateLimitEvent(string status, string window = "five_hour", long resetsAt = 4102444800) => Send(new JsonObject
        {
            ["type"] = "rate_limit_event",
            ["rate_limit_info"] = new JsonObject
            {
                ["status"] = status, ["rateLimitType"] = window, ["resetsAt"] = resetsAt, ["utilization"] = 0.97
            },
            ["session_id"] = "s-1"
        });
        var turnActive = false;
        // A /compact waiting for an interrupt (compact-hang, #121).
        var compacting = false;

        void Send(JsonObject message)
        {
            message["session_id"] = sessionId;
            Console.WriteLine(message.ToJsonString());
        }

        void Assistant(string text) => Send(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["id"] = $"msg_{turns}",
                ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text })
            }
        });

        void Result(bool success, string text)
        {
            turnActive = false;
            waitingFor = null;
            Send(new JsonObject
            {
                ["type"] = "result",
                ["subtype"] = success ? "success" : "error_during_execution",
                ["is_error"] = !success,
                ["result"] = text
            });
        }

        void ControlRequest(string requestId, JsonObject request)
        {
            waitingFor = requestId;
            Send(new JsonObject { ["type"] = "control_request", ["request_id"] = requestId, ["request"] = request });
        }

        while (Console.In.ReadLine() is { } line)
        {
            var message = JsonNode.Parse(line)!.AsObject();
            switch ((string?)message["type"])
            {
                case "control_request":
                    var request = message["request"]!.AsObject();
                    if ((string?)request["subtype"] == "set_permission_mode")
                    {
                        var requested = (string?)request["mode"];
                        if (args.Contains("reject-mode"))
                            Send(ControlResponse((string)message["request_id"]!, "error", "mode rejected"));
                        else
                        {
                            mode = requested == "manual" ? "default" : requested!;
                            Send(ControlResponse((string)message["request_id"]!, "success", payload:
                                args.Contains("missing-mode") ? new JsonObject() : new JsonObject { ["mode"] = mode }));
                        }
                        break;
                    }
                    if ((string?)request["subtype"] == "get_usage")
                    {
                        // Scenarios: old-cli, hang-usage, api-key, no-auth, usage-down, partial-usage, model-limits,
                        // usage-empty, usage-no-discriminator, usage-null-discriminator, percent-out-of-range.
                        if (args.Contains("hang-usage")) break;
                        Send(args.Contains("old-cli")
                            ? ControlResponse((string)message["request_id"]!, "error",
                                "Unsupported control request subtype: get_usage")
                            : request["skip_behaviors"]?.GetValue<bool>() != true
                                ? ControlResponse((string)message["request_id"]!, "error", "behaviors scan not expected")
                                : ControlResponse((string)message["request_id"]!, "success", payload: Usage(args)));
                        break;
                    }
                    // The provider refuses the start by its usage limit (#403).
                    if ((string?)request["subtype"] == "initialize" && args.Contains("limit-init"))
                    {
                        Send(ControlResponse((string)message["request_id"]!, "error", "429 rate_limit_error: usage limit reached."));
                        break;
                    }
                    if ((string?)request["subtype"] == "initialize" && args.Contains("reject-init"))
                    {
                        Send(ControlResponse((string)message["request_id"]!, "error", "initialize rejected"));
                        break;
                    }

                    Send(ControlResponse((string)message["request_id"]!, "success",
                        payload: (string?)request["subtype"] == "initialize" ? Initialize(args) : null));
                    if ((string?)request["subtype"] == "interrupt" && compacting)
                    {
                        // Shaped like Claude Code 2.1.287 (#119): the compaction fails and the history stays.
                        compacting = false;
                        Send(new JsonObject
                        {
                            ["type"] = "system", ["subtype"] = "status", ["status"] = null,
                            ["compact_result"] = "failed", ["compact_error"] = "API Error: Request was aborted."
                        });
                        Assistant("Compaction canceled.");
                        Result(true, "");
                    }
                    else if ((string?)request["subtype"] == "interrupt" && turnActive && limitSignaled)
                    {
                        // The failed result repeats the refusal already signaled in the turn (#403).
                        limitSignaled = false;
                        Result(false, "429 rate_limit_error: usage limit reached.");
                    }
                    else if ((string?)request["subtype"] == "interrupt" && turnActive && args.Contains("limit-on-interrupt"))
                    {
                        // The provider's limit arrives with the interrupt already requested: only errors carry it (#403).
                        turnActive = false;
                        waitingFor = null;
                        Send(new JsonObject
                        {
                            ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                            ["errors"] = new JsonArray("429 rate_limit_error: usage limit reached.")
                        });
                    }
                    else if ((string?)request["subtype"] == "interrupt" && turnActive)
                    {
                        Result(false, "");
                    }

                    break;
                case "control_response":
                    var response = message["response"]!.AsObject();
                    if ((string?)response["request_id"] != waitingFor)
                    {
                        break;
                    }

                    var decision = response["response"]!.AsObject();
                    if (waitingFor == "perm-write")
                    {
                        var allowed = (string?)decision["behavior"] == "allow";
                        Send(new JsonObject
                        {
                            ["type"] = "user",
                            ["message"] = new JsonObject
                            {
                                ["role"] = "user",
                                ["content"] = new JsonArray(new JsonObject
                                {
                                    ["type"] = "tool_result",
                                    ["tool_use_id"] = "toolu_write",
                                    ["content"] = allowed ? "File created successfully" : (string?)decision["message"],
                                    ["is_error"] = !allowed
                                })
                            }
                        });
                        // Reports the destination of every permission update Claude would apply ("once" if none).
                        var scope = decision["updatedPermissions"] is JsonArray { Count: > 0 } updates
                            ? string.Join(",", updates.Select(update => (string?)update!["destination"]))
                            : "once";
                        Assistant(allowed ? $"allow:{scope}" : $"deny:{decision["message"]}");
                    }
                    else
                    {
                        Assistant("answers:" + decision["updatedInput"]!["answers"]!.ToJsonString());
                    }

                    Result(true, "done");
                    break;
                case "user" when message["message"]!["content"] is JsonValue compact && (string?)compact == "/compact":
                    // Shaped like Claude Code 2.1.287 (#119): status, boundary with the token counts, the summary
                    // replayed as a user message and a result without a turn; the session_id stays. Scenarios:
                    // compact-empty (nothing to compact), compact-fail (failed status), compact-hang (until interrupt).
                    if (args.Contains("compact-empty"))
                    {
                        Assistant("Error: No messages to compact");
                        Result(true, "");
                        break;
                    }
                    Send(new JsonObject { ["type"] = "system", ["subtype"] = "status", ["status"] = "compacting" });
                    if (args.Contains("compact-hang"))
                    {
                        compacting = true;
                        break;
                    }
                    if (args.Contains("compact-fail"))
                    {
                        Send(new JsonObject
                        {
                            ["type"] = "system", ["subtype"] = "status", ["status"] = null,
                            ["compact_result"] = "failed", ["compact_error"] = "API Error: overloaded"
                        });
                        Result(true, "");
                        break;
                    }
                    Send(new JsonObject { ["type"] = "system", ["subtype"] = "status", ["status"] = null, ["compact_result"] = "success" });
                    Send(new JsonObject { ["type"] = "system", ["subtype"] = "init", ["cwd"] = Environment.CurrentDirectory });
                    Send(new JsonObject
                    {
                        ["type"] = "system", ["subtype"] = "compact_boundary",
                        ["compact_metadata"] = new JsonObject { ["trigger"] = "manual", ["pre_tokens"] = 5201, ["post_tokens"] = 592 }
                    });
                    Send(new JsonObject
                    {
                        ["type"] = "user",
                        ["message"] = new JsonObject { ["role"] = "user", ["content"] = "This session is being continued..." }
                    });
                    Result(true, "");
                    break;
                case "user" when message["message"]!["content"] is JsonValue clear && (string?)clear == "/clear":
                    // Shaped like Claude Code 2.1.287 (#119): conversation_reset, then init and a result under a new
                    // session_id. Scenarios: clear-hang (no answer), clear-unconfirmed (a result without the reset).
                    if (args.Contains("clear-hang")) break;
                    if (!args.Contains("clear-unconfirmed"))
                    {
                        Send(new JsonObject
                        {
                            ["type"] = "conversation_reset", ["trigger"] = "clear",
                            ["new_conversation_id"] = Guid.NewGuid().ToString()
                        });
                        sessionId = Guid.NewGuid().ToString();
                        turns = 0;
                        Send(new JsonObject { ["type"] = "system", ["subtype"] = "init", ["cwd"] = Environment.CurrentDirectory });
                    }
                    Result(true, "");
                    break;
                case "user":
                    turns++;
                    turnActive = true;
                    Send(new JsonObject { ["type"] = "system", ["subtype"] = "init", ["cwd"] = Environment.CurrentDirectory });
                    if (message["message"]!["content"] is JsonArray blocks)
                    {
                        // Reports every content block in order: what a turn with attachments sent (#95).
                        Assistant("content:" + string.Join("|", blocks.Select(Describe)));
                        Result(true, "done");
                        break;
                    }

                    var scenario = (string?)message["message"]!["content"];
                    switch (scenario)
                    {
                        case "session":
                            Assistant($"session:{sessionId};turn:{turns};mode:{mode}");
                            Result(true, "done");
                            break;
                        case "mode":
                            Assistant($"mode:{mode}");
                            Result(true, "done");
                            break;
                        case "usage":
                            // result.usage as Claude Code reports it (#148): fresh, cache-written and cache-read input.
                            Assistant("usage");
                            turnActive = false;
                            Send(new JsonObject
                            {
                                ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["result"] = "usage",
                                ["num_turns"] = 1, ["duration_api_ms"] = 5,
                                ["usage"] = new JsonObject
                                {
                                    ["input_tokens"] = 12, ["cache_creation_input_tokens"] = 100,
                                    ["cache_read_input_tokens"] = 3000, ["output_tokens"] = 7
                                }
                            });
                            break;
                        case "pong":
                            Send(StreamEvent(new JsonObject
                            {
                                ["type"] = "message_start",
                                ["message"] = new JsonObject { ["id"] = $"msg_{turns}" }
                            }));
                            foreach (var part in new[] { "po", "ng" })
                            {
                                Send(StreamEvent(new JsonObject
                                {
                                    ["type"] = "content_block_delta",
                                    ["index"] = 0,
                                    ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = part }
                                }));
                            }

                            Assistant($"pong {turns}");
                            Result(true, $"pong {turns}");
                            break;
                        case "write" or "write-persistent" or "write-mixed":
                            var input = new JsonObject { ["file_path"] = "notes.txt", ["content"] = "hi" };
                            Send(new JsonObject
                            {
                                ["type"] = "assistant",
                                ["message"] = new JsonObject
                                {
                                    ["id"] = $"msg_{turns}",
                                    ["content"] = new JsonArray(new JsonObject
                                    {
                                        ["type"] = "tool_use", ["id"] = "toolu_write", ["name"] = "Write",
                                        ["input"] = input.DeepClone()
                                    })
                                }
                            });
                            ControlRequest("perm-write", new JsonObject
                            {
                                ["subtype"] = "can_use_tool",
                                ["tool_name"] = "Write",
                                ["input"] = input,
                                ["permission_suggestions"] = WriteSuggestions((string)message["message"]!["content"]!),
                                ["tool_use_id"] = "toolu_write"
                            });
                            break;
                        case "ask":
                            ControlRequest("ask-color", new JsonObject
                            {
                                ["subtype"] = "can_use_tool",
                                ["tool_name"] = "AskUserQuestion",
                                ["input"] = new JsonObject
                                {
                                    ["questions"] = new JsonArray(new JsonObject
                                    {
                                        ["question"] = "Which color?",
                                        ["header"] = "Color",
                                        ["options"] = new JsonArray(
                                            new JsonObject { ["label"] = "red", ["description"] = "Red" },
                                            new JsonObject { ["label"] = "blue", ["description"] = "Blue" }),
                                        ["multiSelect"] = false
                                    })
                                }
                            });
                            break;
                        case "slow":
                            // Output of a turn that only ends when interrupted.
                            Assistant("working");
                            break;
                        case "fail":
                            Result(false, "boom");
                            break;
                        case "limit":
                            // The turn ends refused by the provider's usage limit (#403).
                            Result(false, "429 rate_limit_error: usage limit reached.");
                            break;
                        case "limit-signal":
                            // A warning is not a refusal; the rejected status is, with the result still pending (#403).
                            RateLimitEvent("allowed_warning");
                            RateLimitEvent("rejected");
                            RateLimitEvent("rejected");
                            limitSignaled = true;
                            break;
                        case "limit-windows":
                            // Two windows refused in the same turn, each repeated, the result still pending (#403): the
                            // second window (another reset) is a new refusal; the identical repetitions are not.
                            RateLimitEvent("rejected");
                            RateLimitEvent("rejected");
                            RateLimitEvent("rejected", "seven_day", 4103049600);
                            RateLimitEvent("rejected", "seven_day", 4103049600);
                            limitSignaled = true;
                            break;
                        case "limit-assistant":
                            // The assistant envelope marks the limit with a generic text, the result still pending (#403).
                            Send(new JsonObject
                            {
                                ["type"] = "assistant",
                                ["message"] = new JsonObject
                                {
                                    ["id"] = $"msg_{turns}", ["role"] = "assistant",
                                    ["content"] = new JsonArray(new JsonObject
                                    {
                                        ["type"] = "text", ["text"] = "API Error: request refused."
                                    })
                                },
                                ["error"] = "rate_limit",
                                ["session_id"] = "s-1"
                            });
                            limitSignaled = true;
                            break;
                        case "rate-warning":
                            // Allowed states only: no refusal (#403).
                            RateLimitEvent("allowed_warning");
                            RateLimitEvent("allowed");
                            Assistant("still allowed");
                            Result(true, "done");
                            break;
                        case "auth-unknown" or "auth-after-limit" or "auth-failed" or "auth-revoked-twice":
                            // Credential refusals of the provider (#511): an API error envelope with a 401 and error unknown; a
                            // 401 "OAuth token revoked" with error rate_limit after a rejected window; authentication_failed with
                            // a text that does not name it; two envelopes 401 "OAuth token revoked" with error rate_limit and no
                            // rejected window. Each followed by a generic result.
                            if (scenario == "auth-after-limit") RateLimitEvent("rejected");
                            for (var envelope = scenario == "auth-revoked-twice" ? 2 : 1; envelope > 0; envelope--)
                            Send(new JsonObject
                            {
                                ["type"] = "assistant",
                                ["message"] = new JsonObject
                                {
                                    ["id"] = $"msg_{turns}", ["role"] = "assistant",
                                    ["content"] = new JsonArray(new JsonObject
                                    {
                                        ["type"] = "text", ["text"] = scenario switch
                                        {
                                            "auth-unknown" => "HTTP 401 Unauthorized",
                                            "auth-after-limit" or "auth-revoked-twice" => "HTTP 401 OAuth token revoked",
                                            _ => "Please run /login."
                                        }
                                    })
                                },
                                ["error"] = scenario switch
                                {
                                    "auth-unknown" => "unknown", "auth-after-limit" or "auth-revoked-twice" => "rate_limit",
                                    _ => "authentication_failed"
                                },
                                ["isApiErrorMessage"] = true
                            });
                            turnActive = false;
                            waitingFor = null;
                            Send(new JsonObject
                            {
                                ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                                ["result"] = "Execution error"
                            });
                            break;
                        case "auth-errors" or "auth-result":
                            // The 401 only in errors of a generic result, or the revoked token in the result itself (#511).
                            turnActive = false;
                            waitingFor = null;
                            Send(new JsonObject
                            {
                                ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                                ["result"] = scenario == "auth-result" ? "OAuth token revoked. Please run /login." : "Execution error",
                                ["errors"] = scenario == "auth-errors"
                                    ? new JsonArray("API Error: 401 {\"type\":\"error\",\"error\":{\"type\":\"authentication_error\"}}")
                                    : new JsonArray()
                            });
                            break;
                        case "auth-limit-mixed-errors" or "auth-limit-mixed-assistant" or "auth-limit-mixed-after-limit":
                            // A 401 and a 429 in the same text (#511): after an assistant 401 with error unknown, a generic result whose
                            // only error carries both; or one assistant envelope (error rate_limit) carrying both, then a generic result;
                            // or a rejected window, then the 401 envelope and the result with both.
                            if (scenario == "auth-limit-mixed-after-limit") RateLimitEvent("rejected");
                            Send(new JsonObject
                            {
                                ["type"] = "assistant",
                                ["message"] = new JsonObject
                                {
                                    ["id"] = $"msg_{turns}", ["role"] = "assistant",
                                    ["content"] = new JsonArray(new JsonObject
                                    {
                                        ["type"] = "text", ["text"] = scenario == "auth-limit-mixed-assistant"
                                            ? "HTTP 401 OAuth token revoked; HTTP 429 Too Many Requests"
                                            : "HTTP 401 Unauthorized"
                                    })
                                },
                                ["error"] = scenario == "auth-limit-mixed-assistant" ? "rate_limit" : "unknown",
                                ["isApiErrorMessage"] = true
                            });
                            turnActive = false;
                            waitingFor = null;
                            Send(new JsonObject
                            {
                                ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                                ["result"] = "Execution error",
                                ["errors"] = scenario == "auth-limit-mixed-assistant"
                                    ? new JsonArray()
                                    : new JsonArray("HTTP 401 Unauthorized; HTTP 429 Too Many Requests")
                            });
                            break;
                        case "limit-errors":
                            // A generic result; the limit comes only in errors (#403).
                            turnActive = false;
                            waitingFor = null;
                            Send(new JsonObject
                            {
                                ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true,
                                ["result"] = "Execution error",
                                ["errors"] = new JsonArray("429 rate_limit_error: usage limit reached.")
                            });
                            break;
                        case "garbage":
                            Console.WriteLine("this is not json");
                            break;
                        case "crash":
                            return 5;
                        case "effort":
                            Assistant("effort:" + (ValueAfter(args, "--effort") ?? "default"));
                            Result(true, "done");
                            break;
                        case "model":
                            // Reports the --model the session was started with.
                            Assistant("model:" + (ValueAfter(args, "--model") ?? "default"));
                            Result(true, "done");
                            break;
                    }

                    break;
            }
        }

        return 0;
    }

    // Images are reported by media type and decoded size, never by content.
    private static string Describe(JsonNode? block) => (string?)block!["type"] switch
    {
        "text" => "text:" + (string?)block["text"],
        "image" => $"image:{(string?)block["source"]!["media_type"]}:" +
                   Convert.FromBase64String((string)block["source"]!["data"]!).Length,
        var other => other ?? "?"
    };

    // "write" offers only a session suggestion, "write-persistent" only persistent ones, "write-mixed" both.
    private static JsonArray WriteSuggestions(string prompt)
    {
        var session = new JsonObject { ["type"] = "setMode", ["mode"] = "acceptEdits", ["destination"] = "session" };
        JsonObject Rule(string destination) => new()
        {
            ["type"] = "addRules",
            ["rules"] = new JsonArray(new JsonObject { ["toolName"] = "Write" }),
            ["behavior"] = "allow",
            ["destination"] = destination
        };

        return prompt switch
        {
            "write-persistent" => [Rule("userSettings"), Rule("projectSettings"), Rule("localSettings")],
            "write-mixed" => [Rule("userSettings"), session, Rule("projectSettings"), Rule("session"),
                Rule("localSettings")],
            _ => [session]
        };
    }

    // The models part of the initialize response, shaped like Claude Code 2.1.286: "default" is the CLI default itself
    // and names the model it resolves to.
    private static JsonObject Initialize(string[] args)
    {
        JsonObject Model(string value, string resolved, string displayName, bool effort = true)
        {
            var model = new JsonObject
            {
                ["value"] = value, ["resolvedModel"] = resolved, ["displayName"] = displayName
            };
            if (effort)
            {
                model["supportsEffort"] = true;
                model["supportedEffortLevels"] = new JsonArray("low", "medium", "high");
            }

            return model;
        }

        return new JsonObject
        {
            // Shaped like Claude Code 2.1.287 for a claude.ai login, an API key and no login; e-mail is fake.
            ["account"] = args.Contains("api-key")
                ? new JsonObject { ["tokenSource"] = "claude.ai", ["apiKeySource"] = "ANTHROPIC_API_KEY", ["apiProvider"] = "firstParty" }
                : args.Contains("no-auth")
                    ? new JsonObject { ["tokenSource"] = "none", ["apiProvider"] = "firstParty" }
                    : new JsonObject
                    {
                        ["email"] = "fake@example.invalid", ["subscriptionType"] = "Claude Pro", ["apiProvider"] = "firstParty"
                    },
            ["models"] = new JsonArray(
                Model("default", "claude-opus-test", "Default (recommended)"),
                Model("opus", "claude-opus-test", "Opus Test"),
                Model("sonnet", "claude-sonnet-test", "Sonnet Test"),
                Model("claude-legacy-test", "claude-legacy-test", "Legacy Test", effort: false))
        };
    }

    // The quota part of the get_usage answer (#117), shaped like Claude Code 2.1.287: utilization is 0–100 and resets_at
    // is ISO 8601. limits and the code-named keys are outside the documented schema, like the real answer.
    private static JsonObject Usage(string[] args)
    {
        JsonObject Window(double? utilization, string? resetsAt) => new()
        {
            ["utilization"] = utilization, ["resets_at"] = resetsAt, ["limit_dollars"] = null
        };

        if (args.Contains("usage-empty")) return new JsonObject();
        if (args.Contains("usage-no-discriminator"))
            return new JsonObject { ["subscription_type"] = "pro", ["rate_limits"] = new JsonObject() };
        if (args.Contains("usage-null-discriminator"))
            return new JsonObject { ["subscription_type"] = "pro", ["rate_limits_available"] = null, ["rate_limits"] = null };
        if (args.Contains("api-key") || args.Contains("no-auth"))
            return new JsonObject { ["subscription_type"] = null, ["rate_limits_available"] = false, ["rate_limits"] = null };
        if (args.Contains("usage-down"))
            return new JsonObject { ["subscription_type"] = "pro", ["rate_limits_available"] = true, ["rate_limits"] = null };
        var limits = args.Contains("partial-usage")
            ? new JsonObject { ["five_hour"] = Window(41, null), ["seven_day"] = null }
            : new JsonObject
            {
                ["five_hour"] = Window(41, "2100-01-01T05:19:59.531475+00:00"),
                ["seven_day"] = Window(args.Contains("percent-out-of-range") ? 150 : 58, "2100-01-03T04:59:59.531502+00:00"),
                ["seven_day_opus"] = args.Contains("model-limits") ? Window(73.5, "2100-01-03T04:59:59+00:00") : null,
                ["seven_day_sonnet"] = null,
                ["seven_day_oauth_apps"] = null,
                ["iguana_necktie"] = Window(0, "2100-02-01T07:59:00+00:00"),
                ["limits"] = new JsonArray(new JsonObject { ["kind"] = "session", ["group"] = "session", ["percent"] = 41 })
            };
        if (args.Contains("model-limits"))
            limits["model_scoped"] = new JsonArray(new JsonObject
            {
                ["display_name"] = "Fable", ["utilization"] = 12, ["resets_at"] = "2100-01-03T04:59:59+00:00"
            });
        return new JsonObject
        {
            ["session"] = new JsonObject { ["total_cost_usd"] = 0 },
            ["subscription_type"] = "pro",
            ["rate_limits_available"] = true,
            ["rate_limits"] = limits,
            ["behaviors"] = null
        };
    }

    private static JsonObject ControlResponse(string requestId, string subtype, string? error = null,
        JsonObject? payload = null)
    {
        var response = new JsonObject { ["subtype"] = subtype, ["request_id"] = requestId };
        if (error is null)
        {
            response["response"] = payload ?? new JsonObject();
        }
        else
        {
            response["error"] = error;
        }

        return new JsonObject { ["type"] = "control_response", ["response"] = response };
    }

    private static JsonObject StreamEvent(JsonObject streamEvent) =>
        new() { ["type"] = "stream_event", ["event"] = streamEvent };

    private static string? ValueAfter(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}

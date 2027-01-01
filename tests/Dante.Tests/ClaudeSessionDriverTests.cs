using System.Diagnostics;
using Dante.Application.Agentes;
using Dante.Application.Anexos;
using Dante.Infrastructure.Agentes;
using Dante.ProcessProbe;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;

namespace Dante.Tests;

// Drives ClaudeSessionDriver against FakeClaude (Dante.ProcessProbe): a real child process speaking stream-json,
// without the Claude CLI or any call to Anthropic.
public sealed class ClaudeSessionDriverTests
{
    [Fact]
    public async Task ModeChangesAreConfirmedOnTheSameProcessAcrossAllModes()
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        foreach (var mode in new[] { AgentPermissionProfile.Auto, AgentPermissionProfile.Manual, AgentPermissionProfile.Plan, AgentPermissionProfile.Manual })
        {
            await driver.ChangeModeAsync(mode);
            await driver.StartTurnAsync("mode");
            Assert.Equal("mode:" + (mode == AgentPermissionProfile.Manual ? "default" : AgentSessionModes.Name(mode)),
                (await ReadTurnAsync(events)).OfType<MessageCompletedEvent>().Single().Text);
            Assert.False(HasExited(started.ProcessId));
        }
        Assert.Single(launcher.Requests);
    }

    [Theory]
    [InlineData("reject-mode", false)]
    [InlineData("missing-mode", true)]
    public async Task ModeRefusalOrMissingConfirmationIsNeverSuccess(string scenario, bool unconfirmed)
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher(scenario));
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        if (unconfirmed) await Assert.ThrowsAsync<AgentModeUnconfirmedException>(() => driver.ChangeModeAsync(AgentPermissionProfile.Plan));
        else await Assert.ThrowsAsync<AgentProtocolException>(() => driver.ChangeModeAsync(AgentPermissionProfile.Plan));
    }

    [Fact]
    public async Task EffortIsKeptAcrossTurnsInPlanMode()
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, IsGeneral: true,
            Profile: AgentPermissionProfile.Plan, ModelSelection: new AgentModelSelection("opus", "high")));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        await driver.StartTurnAsync("effort");
        var first = await ReadTurnAsync(events);
        await driver.StartTurnAsync("effort");
        var second = await ReadTurnAsync(events);
        Assert.Equal("effort:high", first.OfType<MessageCompletedEvent>().Single().Text);
        Assert.Equal("effort:high", second.OfType<MessageCompletedEvent>().Single().Text);
    }

    // #95: images go as base64 image blocks, each after its label, in the order sent and before the user's text.
    [Fact]
    public async Task ImagesGoAsLabeledBase64BlocksBeforeTheText()
    {
        var directory = Directory.CreateTempSubdirectory("dante-claude-images-").FullName;
        try
        {
            var png = TestImages.Png(10, 10);
            var jpeg = TestImages.Jpeg(20, 10);
            File.WriteAllBytes(Path.Combine(directory, "A000001.png"), png);
            File.WriteAllBytes(Path.Combine(directory, "A000002.jpg"), jpeg);
            await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
            await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
            await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

            await driver.StartTurnAsync(new AgentInput("compare os prints",
            [
                new Attachment("A000001", Owner, AttachmentKind.Image, "image/png", Path.Combine(directory, "A000001.png"),
                    png.Length, 10, 10, "antes.png"),
                new Attachment("A000002", Owner, AttachmentKind.Image, "image/jpeg", Path.Combine(directory, "A000002.jpg"),
                    jpeg.Length, 20, 10, null)
            ]));
            var turn = await ReadTurnAsync(events);

            Assert.Equal($"content:text:Imagem 1 (antes.png):|image:image/png:{png.Length}|text:Imagem 2:|" +
                $"image:image/jpeg:{jpeg.Length}|text:compare os prints", turn.OfType<MessageCompletedEvent>().Single().Text);
            // Text-only turns keep the plain string content.
            await driver.StartTurnAsync("pong");
            Assert.Contains("pong 2", (await ReadTurnAsync(events)).OfType<MessageCompletedEvent>().Select(item => item.Text));
        }
        finally { Directory.Delete(directory, true); }
    }

    // #128: Claude would run it as /clear or /compact. The driver refuses it before writing, so the fake counts the
    // next turn as the first one.
    [Theory]
    [InlineData("/clear", false)]
    [InlineData("  /compact", false)]
    [InlineData("\n/clear agora", false)]
    [InlineData("/clear", true)]
    public async Task UserTextStartingWithACommandNeverReachesTheProcess(string text, bool withImage)
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        IReadOnlyList<Attachment> images = withImage
            ? [new Attachment("A000001", Owner, AttachmentKind.Image, "image/png", "/nao/existe.png", 10, 10, 10, null)]
            : [];

        var exception = await Assert.ThrowsAsync<AgentInputRejectedException>(() =>
            driver.StartTurnAsync(new AgentInput(text, images)));

        Assert.Contains("barra no início", exception.Message);
        await driver.StartTurnAsync("pong");
        var turn = await ReadTurnAsync(events);
        Assert.Single(turn.OfType<TurnStartedEvent>());
        Assert.Equal("pong 1", turn.OfType<MessageCompletedEvent>().Single().Text);
    }

    // #148: the usage of the result reaches the completion; input adds the cached input, and "pong" reports none.
    [Fact]
    public async Task ResultUsageIsReportedWithTheTurnCompletion()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        await driver.StartTurnAsync("usage");
        Assert.Equal(new AgentTokenUsage(3112, 7, 3000), (await ReadTurnAsync(events)).OfType<TurnCompletedEvent>().Single().Usage);
        await driver.StartTurnAsync("pong");
        Assert.Null((await ReadTurnAsync(events)).OfType<TurnCompletedEvent>().Single().Usage);
    }

    // #120: /clear is the driver's own message; it is confirmed by conversation_reset and the result, gives a new
    // session_id, emits no conversation event and keeps the process and the mode changed at runtime.
    [Fact]
    public async Task ClearIsConfirmedByTheResetAndStartsAnEmptyConversationInTheSameProcess()
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        await driver.ChangeModeAsync(AgentPermissionProfile.Plan);
        await driver.StartTurnAsync("pong");
        Assert.Equal("pong 1", (await ReadTurnAsync(events)).OfType<MessageCompletedEvent>().Single().Text);

        var cleared = await driver.ClearContextAsync();

        Assert.NotEqual(started.UpstreamSessionId, cleared.UpstreamSessionId);
        await driver.StartTurnAsync("session");
        var turn = await ReadTurnAsync(events);
        Assert.IsType<TurnStartedEvent>(turn[0]);
        Assert.Equal($"session:{cleared.UpstreamSessionId};turn:1;mode:plan",
            turn.OfType<MessageCompletedEvent>().Single().Text);
        Assert.Single(launcher.Requests);
        Assert.False(HasExited(started.ProcessId));
    }

    [Fact]
    public async Task ClearWithoutTheResetKeepsThePreviousConversation()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher("clear-unconfirmed"));
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        await driver.StartTurnAsync("pong");
        await ReadTurnAsync(events);

        await Assert.ThrowsAsync<AgentContextUnchangedException>(() => driver.ClearContextAsync());

        await driver.StartTurnAsync("session");
        Assert.Equal($"session:{started.UpstreamSessionId};turn:2;mode:manual",
            (await ReadTurnAsync(events)).OfType<MessageCompletedEvent>().Single().Text);
    }

    [Fact]
    public async Task ClearWithoutAnyAnswerIsUncertainNotUnchanged()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher("clear-hang"), TimeSpan.FromSeconds(1));
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => driver.ClearContextAsync());

        Assert.IsNotType<AgentContextUnchangedException>(exception);
        Assert.IsType<TimeoutException>(exception);
    }

    // #121: /compact is confirmed by compact_boundary with the CLI's own token counts, keeps the session_id and the
    // history (the fake keeps counting turns) and emits no conversation event.
    [Fact]
    public async Task CompactIsConfirmedByTheBoundaryAndKeepsTheConversation()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        await driver.StartTurnAsync("pong");
        await ReadTurnAsync(events);

        var compacted = await driver.CompactContextAsync();

        Assert.Equal(new AgentContextCompacted(5201, 592), compacted);
        await driver.StartTurnAsync("session");
        var turn = await ReadTurnAsync(events);
        Assert.IsType<TurnStartedEvent>(turn[0]);
        Assert.Equal($"session:{started.UpstreamSessionId};turn:2;mode:manual",
            turn.OfType<MessageCompletedEvent>().Single().Text);
    }

    [Theory]
    [InlineData("compact-empty", "Não havia o que compactar")]
    [InlineData("compact-fail", "API Error: overloaded")]
    public async Task CompactWithoutBoundaryKeepsTheHistory(string scenario, string reason)
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher(scenario));
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        var exception = await Assert.ThrowsAsync<AgentContextUnchangedException>(() => driver.CompactContextAsync());

        Assert.Contains(reason, exception.Message);
        await driver.StartTurnAsync("pong");
        Assert.Single((await ReadTurnAsync(events)).OfType<TurnStartedEvent>());
    }

    [Theory]
    [InlineData(true, "foi cancelada")]
    [InlineData(false, "passou do limite")]
    public async Task CancelledOrLateCompactIsInterruptedUpstreamAndKeepsTheHistory(bool cancel, string reason)
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher("compact-hang"),
            compactTimeout: cancel ? null : TimeSpan.FromSeconds(1));
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        await driver.StartTurnAsync("pong");
        await ReadTurnAsync(events);
        using var cancellation = new CancellationTokenSource(cancel ? TimeSpan.FromMilliseconds(300) : Timeout);

        var exception = await Assert.ThrowsAsync<AgentContextUnchangedException>(() =>
            driver.CompactContextAsync(cancellation.Token));

        Assert.Contains(reason, exception.Message);
        await driver.StartTurnAsync("session");
        Assert.Contains(";turn:2;", (await ReadTurnAsync(events)).OfType<MessageCompletedEvent>().Single().Text);
    }

    private const long Owner = 42;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task StartsOneStructuredProcessWithoutThePromptOnTheCommandLine()
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);

        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));

        var request = Assert.Single(launcher.Requests);
        Assert.Equal(AgentKind.Claude, request.Agent);
        Assert.Equal(AppContext.BaseDirectory, request.WorkingDirectory);
        Assert.False(request.IsGeneral);
        Assert.True(Guid.TryParse(started.UpstreamSessionId, out _));
        Assert.Equal(
        [
            "--print", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--include-partial-messages", "--session-id", started.UpstreamSessionId,
            "--permission-mode", "manual", "--permission-prompt-tool", "stdio"
        ], request.Arguments.Take(13));
        Assert.Equal("--append-system-prompt", request.Arguments[13]);
        Assert.Contains("capacidade interna", request.Arguments[14]);
        Assert.Equal(15, request.Arguments.Count);
        Assert.Equal(AgentDriverCapabilities.Claude, driver.Capabilities);
        Assert.False(HasExited(started.ProcessId));
    }

    // #232 (AD-58): each linked checkout is one --add-dir and the contract closes the appended system prompt.
    [Fact]
    public async Task LinkedRepositoriesAreAddedDirectoriesWithTheContract()
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);

        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory,
            AdditionalDirectories: ["/repos/back", "/repos/shared"], ContextInstructions: "CONTRATO-MULTIRREPOSITORIO"));

        var arguments = Assert.Single(launcher.Requests).Arguments.ToList();
        Assert.Equal(["--add-dir", "/repos/back", "--add-dir", "/repos/shared"], arguments[15..19]);
        Assert.EndsWith("\nCONTRATO-MULTIRREPOSITORIO", arguments[arguments.IndexOf("--append-system-prompt") + 1]);
        Assert.Contains("capacidade interna", arguments[arguments.IndexOf("--append-system-prompt") + 1]);

        var general = new ProbeLauncher();
        await using var generalDriver = new ClaudeSessionDriver(general);
        await Assert.ThrowsAsync<ArgumentException>(() => generalDriver.StartAsync(new AgentSessionStartOptions(
            AppContext.BaseDirectory, IsGeneral: true, AdditionalDirectories: ["/repos/back"])));
        Assert.Empty(general.Requests);
    }

    [Theory]
    [InlineData(AgentPermissionProfile.Manual, "manual")]
    [InlineData(AgentPermissionProfile.Auto, "auto")]
    [InlineData(AgentPermissionProfile.Plan, "plan")]
    public async Task MapsPermissionProfilesAndKeepsGeneralModeRestricted(AgentPermissionProfile profile, string mode)
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);

        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, IsGeneral: true, Profile: profile));

        var request = Assert.Single(launcher.Requests);
        Assert.True(request.IsGeneral);
        var arguments = request.Arguments.ToList();
        Assert.Equal(mode, arguments[arguments.IndexOf("--permission-mode") + 1]);
        Assert.Equal("stdio", arguments[arguments.IndexOf("--permission-prompt-tool") + 1]);
        Assert.Equal(["--restricted", "--strict-mcp-config", "--tools", "Read,Write,Edit,AskUserQuestion"],
            arguments[^4..]);
    }

    [Fact]
    public async Task ChosenModelIsPassedOnceAndKeptForEveryTurn()
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, IsGeneral: true,
            ModelSelection: new AgentModelSelection("opus")));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        await driver.StartTurnAsync("model");
        var first = await ReadTurnAsync(events);
        await driver.StartTurnAsync("model");
        var second = await ReadTurnAsync(events);

        Assert.Equal(["--model", "opus"], Assert.Single(launcher.Requests).Arguments.ToArray()[^2..]);
        Assert.Equal("model:opus", first.OfType<MessageCompletedEvent>().Single().Text);
        Assert.Equal("model:opus", second.OfType<MessageCompletedEvent>().Single().Text);
        // Claude says nothing about the model at start; without a selection no --model is passed.
        Assert.Null(started.Model);
        var defaultLauncher = new ProbeLauncher();
        await using var cliDefault = new ClaudeSessionDriver(defaultLauncher);
        await cliDefault.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory,
            ModelSelection: AgentModelSelection.CliDefault));
        Assert.DoesNotContain("--model", Assert.Single(defaultLauncher.Requests).Arguments);
    }

    [Fact]
    public async Task TwoTurnsRunInTheSameProcessAndStreamDeltas()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        await driver.StartTurnAsync("pong");
        var first = await ReadTurnAsync(events);
        await driver.StartTurnAsync("pong");
        var second = await ReadTurnAsync(events);

        Assert.IsType<TurnStartedEvent>(first[0]);
        Assert.Equal(["po", "ng"], first.OfType<MessageDeltaEvent>().Select(delta => delta.Text));
        Assert.All(first.OfType<MessageDeltaEvent>(), delta => Assert.Equal("msg_1", delta.ItemId));
        Assert.Equal(new MessageCompletedEvent("msg_1", "pong 1"), first.OfType<MessageCompletedEvent>().Single());
        Assert.Equal(AgentTurnOutcome.Completed, Assert.IsType<TurnCompletedEvent>(first[^1]).Outcome);
        // The fake counts turns per process: the second turn reached the same process and session.
        Assert.Equal("pong 2", second.OfType<MessageCompletedEvent>().Single().Text);
        Assert.False(HasExited(started.ProcessId));
    }

    [Fact]
    public async Task ApprovalIsCorrelatedThroughTheSessionAndAppliedForTheSession()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        var session = await StartSessionAsync(driver);
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        var turn = session.Submit("write");
        await driver.StartTurnAsync("write");
        Assert.IsType<TurnStartedEvent>(session.Apply(await NextAsync(events)));
        var tool = Assert.IsType<ToolStartedEvent>(session.Apply(await NextAsync(events)));
        var approval = Assert.IsType<ApprovalRequestedEvent>(session.Apply(await NextAsync(events)));

        Assert.Equal(("toolu_write", AgentToolKind.FileChange, "Write notes.txt"), (tool.ItemId, tool.Kind, tool.Description));
        Assert.Equal((AgentToolKind.FileChange, "Write notes.txt"), (approval.Kind, approval.Action));
        Assert.True(approval.CanApproveForSession);
        Assert.Equal(turn.TurnId, approval.TurnId);
        Assert.Equal(AgentSessionState.WaitingForUser, session.State);

        var response = new AgentApprovalResponse(AgentApprovalDecision.ApproveForSession);
        var resolution = session.Resolve(approval.RequestId, Owner, response);
        Assert.True(resolution.Accepted);
        await driver.RespondAsync(resolution.UpstreamRequestId!, response);
        var rest = await ReadTurnAsync(events);

        var completed = rest.OfType<ToolCompletedEvent>().Single();
        Assert.Equal(("toolu_write", true), (completed.ItemId, completed.Succeeded));
        Assert.Equal(["notes.txt"], rest.OfType<FileChangeEvent>().Single().Paths);
        Assert.Equal("allow:session", rest.OfType<MessageCompletedEvent>().Single().Text);
        // Answered once: a second answer for the same upstream request is refused by the driver as well.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.RespondAsync(resolution.UpstreamRequestId!, response));
    }

    [Fact]
    public async Task PersistentSuggestionsDoNotEnableSessionApproval()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        await driver.StartTurnAsync("write-persistent");
        var approval = await NextOfTypeAsync<ApprovalRequestedEvent>(events);
        Assert.False(approval.CanApproveForSession);

        // Even a session approval that bypasses the registry check carries no persistent permission to Claude.
        await driver.RespondAsync(approval.UpstreamRequestId,
            new AgentApprovalResponse(AgentApprovalDecision.ApproveForSession));
        var rest = await ReadTurnAsync(events);

        Assert.Equal("allow:once", rest.OfType<MessageCompletedEvent>().Single().Text);
    }

    [Fact]
    public async Task SessionApprovalForwardsOnlySessionScopedSuggestions()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        await driver.StartTurnAsync("write-mixed");
        var approval = await NextOfTypeAsync<ApprovalRequestedEvent>(events);
        Assert.True(approval.CanApproveForSession);

        await driver.RespondAsync(approval.UpstreamRequestId,
            new AgentApprovalResponse(AgentApprovalDecision.ApproveForSession));
        var rest = await ReadTurnAsync(events);

        // Two of the five suggestions are session-scoped; userSettings, projectSettings and localSettings never go back.
        Assert.Equal("allow:session,session", rest.OfType<MessageCompletedEvent>().Single().Text);
    }

    [Fact]
    public async Task DeniedApprovalCarriesTheReasonToClaude()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        await driver.StartTurnAsync("write");
        var approval = await NextOfTypeAsync<ApprovalRequestedEvent>(events);
        await driver.RespondAsync(approval.UpstreamRequestId,
            new AgentApprovalResponse(AgentApprovalDecision.Deny, "não altere arquivos"));
        var rest = await ReadTurnAsync(events);

        Assert.False(rest.OfType<ToolCompletedEvent>().Single().Succeeded);
        Assert.Empty(rest.OfType<FileChangeEvent>());
        Assert.Equal("deny:não altere arquivos", rest.OfType<MessageCompletedEvent>().Single().Text);
    }

    [Fact]
    public async Task UserInputQuestionsAreAnsweredByQuestionId()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        await driver.StartTurnAsync("ask");
        var input = await NextOfTypeAsync<UserInputRequestedEvent>(events);
        var question = Assert.Single(input.Questions);
        Assert.Equal(("q1", "Which color?"), (question.Id, question.Text));
        Assert.Equal(["red", "blue"], question.Options);

        await Assert.ThrowsAsync<ArgumentException>(() => driver.RespondAsync(input.UpstreamRequestId,
            new AgentApprovalResponse(AgentApprovalDecision.ApproveOnce)));
        await Assert.ThrowsAsync<ArgumentException>(() => driver.RespondAsync(input.UpstreamRequestId,
            new AgentInputResponse(new Dictionary<string, string> { ["q9"] = "blue" })));
        await driver.RespondAsync(input.UpstreamRequestId,
            new AgentInputResponse(new Dictionary<string, string> { ["q1"] = "blue" }));
        var rest = await ReadTurnAsync(events);

        Assert.Equal("""answers:{"Which color?":"blue"}""", rest.OfType<MessageCompletedEvent>().Single().Text);
        Assert.Equal(AgentTurnOutcome.Completed, rest.OfType<TurnCompletedEvent>().Single().Outcome);
    }

    [Fact]
    public async Task InterruptEndsTheTurnButKeepsTheSession()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        await driver.StartTurnAsync("slow");
        // The turn has not ended yet: its output already arrived.
        Assert.Equal("working", (await NextOfTypeAsync<MessageCompletedEvent>(events)).Text);
        await driver.InterruptTurnAsync();
        var interrupted = await NextOfTypeAsync<TurnCompletedEvent>(events);
        await driver.StartTurnAsync("pong");
        var next = await ReadTurnAsync(events);

        Assert.Equal(AgentTurnOutcome.Interrupted, interrupted.Outcome);
        Assert.Equal(AgentTurnOutcome.Completed, next.OfType<TurnCompletedEvent>().Single().Outcome);
        Assert.False(HasExited(started.ProcessId));
        await Assert.ThrowsAsync<NotSupportedException>(() => driver.SteerAsync("desvio"));
    }

    [Fact]
    public async Task FailedTurnReportsTheErrorAndTheSessionContinues()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();

        await driver.StartTurnAsync("fail");
        var failed = (await ReadTurnAsync(events)).OfType<TurnCompletedEvent>().Single();
        await driver.StartTurnAsync("pong");
        var next = await ReadTurnAsync(events);

        Assert.Equal(new TurnCompletedEvent(AgentTurnOutcome.Failed, "boom"), failed);
        Assert.Equal(AgentTurnOutcome.Completed, next.OfType<TurnCompletedEvent>().Single().Outcome);
    }

    [Theory]
    [InlineData("garbage", "fora do protocolo")]
    [InlineData("crash", "código 5")]
    public async Task ProtocolErrorsEndTheEventStreamAndTheProcess(string scenario, string message)
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));

        await driver.StartTurnAsync(scenario);
        var error = await Assert.ThrowsAsync<AgentProtocolException>(() => ReadToEndAsync(driver));

        Assert.Contains(message, error.Message);
        await WaitUntilExitedAsync(started.ProcessId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => driver.StartTurnAsync("pong"));
    }

    [Fact]
    public async Task CloseEndsTheProcessAndTheEventStream()
    {
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        var started = await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));

        await driver.CloseAsync().WaitAsync(Timeout);

        Assert.Empty(await ReadToEndAsync(driver));
        Assert.True(HasExited(started.ProcessId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => driver.StartTurnAsync("pong"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => driver.InterruptTurnAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory)));
    }

    [Fact]
    public async Task RejectedInitializeFailsTheStartWithoutLeavingAProcess()
    {
        var launcher = new ProbeLauncher("reject-init");
        await using var driver = new ClaudeSessionDriver(launcher);

        var error = await Assert.ThrowsAsync<AgentProtocolException>(
            () => driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory)));

        Assert.Contains("initialize rejected", error.Message);
        await WaitUntilExitedAsync(launcher.Started.Single().ProcessId);
    }

    // #403 (AD-133): initialize refused by the provider's limit closes the account before the driver disposes the process and
    // before the start fails. Plenty of slots in the same account: the refusal comes from the limit, with the reset pending.
    [Fact]
    public async Task InitializeRefusedByTheLimitClosesTheAccountBeforeTheDisposal()
    {
        using var conta = new ContaComResetPreso();
        var limite = conta.Limite(AgentKind.Claude);
        var launcher = new ProbeLauncher("limit-init");
        await using var driver = new ClaudeSessionDriver(launcher);
        var vistos = new System.Collections.Concurrent.ConcurrentQueue<(bool Exited, string? Recusa)>();

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() => driver.StartAsync(new AgentSessionStartOptions(
            AppContext.BaseDirectory, ProviderError: message =>
            {
                limite.Recusa(message);
                // The sink runs before the disposal: the process is alive and the account already refuses.
                vistos.Enqueue((HasExited(launcher.Started.Single().ProcessId),
                    conta.RecusaImediata(AgentKind.Claude)?.Message));
            })));

        var visto = Assert.Single(vistos);
        Assert.False(visto.Exited);
        Assert.Contains("limite do provider", visto.Recusa);
        Assert.Contains("429", error.Message);
        await conta.AguardarLeiturasAsync(1);
        Assert.Equal(1, conta.Leituras);
        Assert.Null(conta.RecusaImediata(AgentKind.Codex));
        await WaitUntilExitedAsync(launcher.Started.Single().ProcessId);
    }

    // #403 (AD-133): a turn ended by the provider's limit closes the account while nobody reads the session's events.
    [Fact]
    public async Task TurnFailedByTheLimitClosesTheAccountBeforeTheEventIsConsumed()
    {
        using var conta = new ContaComResetPreso();
        var limite = conta.Limite(AgentKind.Claude);
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, ProviderError: limite.Recusa));
        Assert.Null(conta.RecusaImediata(AgentKind.Claude));

        // ReadEventsAsync is never called.
        await driver.StartTurnAsync("limit");
        await RecusadaAsync(conta);

        await conta.AguardarLeiturasAsync(1);
        Assert.Equal(1, conta.Leituras);
        Assert.Contains("usage limit", limite.Erro);
        Assert.Null(conta.RecusaImediata(AgentKind.Codex));
    }

    // #403 (AD-133): the failed result is reported with every error field before the outcome is chosen. A generic result with the
    // 429 only in errors, and a limit arriving after an interrupt was requested (the turn ends Interrupted), still close the
    // account, with plenty of slots, while nobody reads the session's events. Each result is reported once.
    [Theory]
    [InlineData("limit-errors")]
    [InlineData("limit-on-interrupt")]
    public async Task FailedResultReportsTheLimitOfItsErrorFieldsBeforeChoosingTheOutcome(string scenario)
    {
        using var conta = new ContaComResetPreso();
        var limite = conta.Limite(AgentKind.Claude);
        var recusas = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher(scenario));
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, ProviderError: message =>
        {
            recusas.Enqueue(message);
            limite.Recusa(message);
        }));

        if (scenario == "limit-errors") await driver.StartTurnAsync("limit-errors");
        else
        {
            await driver.StartTurnAsync("slow");
            await driver.InterruptTurnAsync();
        }
        await RecusadaAsync(conta);

        Assert.Contains("429", Assert.Single(recusas));
        Assert.Contains("usage limit", limite.Erro);
        await conta.AguardarLeiturasAsync(1);
        Assert.Equal(1, conta.Leituras);
        Assert.Null(conta.RecusaImediata(AgentKind.Codex));

        // The event that reaches the session keeps the outcome chosen as before.
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        var completed = await NextOfTypeAsync<TurnCompletedEvent>(events);
        Assert.Equal(scenario == "limit-errors" ? AgentTurnOutcome.Failed : AgentTurnOutcome.Interrupted, completed.Outcome);
    }

    // #403 (AD-133): an explicit limit signal (rate_limit_event rejected, assistant envelope with error rate_limit, even with a
    // generic text) closes the account the moment it arrives, with the result still pending, plenty of slots and nobody reading
    // the session's events. A warning is not a refusal; the repeated rejection and the failed result that follows are the same
    // refusal, reported once.
    [Theory]
    [InlineData("limit-signal")]
    [InlineData("limit-assistant")]
    public async Task ExplicitLimitSignalClosesTheAccountBeforeTheResult(string scenario)
    {
        using var conta = new ContaComResetPreso();
        var limite = conta.Limite(AgentKind.Claude);
        var recusas = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, ProviderError: message =>
        {
            recusas.Enqueue(message);
            limite.Recusa(message);
        }));
        Assert.Null(conta.RecusaImediata(AgentKind.Claude));

        // ReadEventsAsync is not called and the fake keeps the turn open: no result exists yet.
        await driver.StartTurnAsync(scenario);
        await RecusadaAsync(conta);
        Assert.True(Dante.Application.Execucoes.ErroDeLimiteDoProvedor.Parece(Assert.Single(recusas)));
        Assert.NotNull(limite.Erro);
        await conta.AguardarLeiturasAsync(1);
        Assert.Null(conta.RecusaImediata(AgentKind.Codex));

        // The failed result repeats the refusal: not reported again, and the event keeps its outcome.
        await driver.InterruptTurnAsync();
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        await NextOfTypeAsync<TurnCompletedEvent>(events);
        Assert.Single(recusas);
        Assert.Equal(1, conta.Leituras);
    }

    // #403 (AD-133): two windows refused in the same turn are two refusals. The first (five_hour) is read at once with a short
    // reset; the second (seven_day, another reset) reaches the account too, and its reading stays stuck: the account stays closed
    // past the first deadline, and once the reading ends it keeps the longer reset. The identical repetitions of each window and
    // the failed result that follows are the same refusals: two reports and two readings, no more. Nobody reads the events.
    [Fact]
    public async Task TwoRefusedWindowsInTheSameTurnKeepTheLongerReset()
    {
        var inicio = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var relogio = new FilaDuravelPostgreSqlTests.RelogioManual(inicio);
        var leitor = new ResetsEmOrdem(relogio, inicio.AddMinutes(30), inicio.AddHours(3));
        var contas = new Dante.Application.Execucoes.ControleDeContas(
            new Dictionary<AgentKind, Dante.Application.Execucoes.OpcoesDaConta>
            {
                [AgentKind.Claude] = new(8), [AgentKind.Codex] = new(8)
            }, leitor, relogio: relogio);
        var limite = new Dante.Worker.Execucoes.LimiteDaConta(contas, AgentKind.Claude);
        var recusas = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, ProviderError: message =>
        {
            recusas.Enqueue(message);
            limite.Recusa(message);
        }));

        await driver.StartTurnAsync("limit-windows");
        await leitor.AguardarLeiturasAsync(2);
        // The first reading ended with 30 minutes; the second, stuck, still closes the account after that deadline.
        relogio.Avancar(TimeSpan.FromMinutes(31));
        Assert.NotNull(Recusa(contas));
        Assert.Equal(2, recusas.Count);
        Assert.Contains(recusas, r => r.Contains("five_hour"));
        Assert.Contains(recusas, r => r.Contains("seven_day"));

        leitor.Liberar();
        var deadline = DateTime.UtcNow + Timeout;
        while (contas.Situacao().Single(c => c.Conta == AgentKind.Claude).SaturadaAte != inicio.AddHours(3))
        {
            Assert.True(DateTime.UtcNow < deadline, "A conta não guardou o reset mais longo.");
            await Task.Delay(20);
        }
        relogio.Avancar(TimeSpan.FromHours(2));
        Assert.NotNull(Recusa(contas));

        // The failed result repeats the refusals: no other report, no other reading.
        await driver.InterruptTurnAsync();
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        await NextOfTypeAsync<TurnCompletedEvent>(events);
        Assert.Equal(2, recusas.Count);
        Assert.Equal(2, leitor.Leituras);
        Assert.Equal(inicio.AddHours(3), contas.Situacao().Single(c => c.Conta == AgentKind.Claude).SaturadaAte);
    }

    private static Dante.Application.Execucoes.ContaIndisponivelException? Recusa(
        Dante.Application.Execucoes.ControleDeContas contas)
    {
        var tentativa = contas.OcuparAsync(AgentKind.Claude, false, false, default);
        if (tentativa.IsCompletedSuccessfully) tentativa.Result.Dispose();
        return tentativa.Exception?.InnerException as Dante.Application.Execucoes.ContaIndisponivelException;
    }

    // Each reading of the reset answers the account saturated until the next reset of the list. The
    // first reading answers at once; the following ones stay stuck until Liberar.
    private sealed class ResetsEmOrdem(TimeProvider relogio, params DateTimeOffset[] resets)
        : Dante.Application.Uso.IUsageQuotaReader
    {
        private readonly TaskCompletionSource portao = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int leituras;
        public int Leituras => Volatile.Read(ref leituras);

        public void Liberar() => portao.TrySetResult();

        public async Task AguardarLeiturasAsync(int n)
        {
            var prazo = DateTime.UtcNow + Timeout;
            while (Leituras < n)
            {
                Assert.True(DateTime.UtcNow < prazo, $"A leitura {n} do reset não começou.");
                await Task.Delay(10);
            }
        }

        public async Task<Dante.Application.Uso.UsageReport> ReadAsync(AgentKind agent,
            CancellationToken cancellationToken = default)
        {
            var indice = Interlocked.Increment(ref leituras) - 1;
            if (indice > 0) await portao.Task.WaitAsync(cancellationToken);
            var agora = relogio.GetUtcNow();
            var libera = resets[Math.Min(indice, resets.Length - 1)];
            return new Dante.Application.Uso.UsageReport(agent, agora,
                Dante.Application.Uso.QuotaMetric.Of(new(100, libera, TimeSpan.FromHours(5))),
                Dante.Application.Uso.QuotaMetric.Of(new(5, agora.AddDays(3), TimeSpan.FromDays(7))), []);
        }
    }

    // #511 (AD-168): a credential refusal of the provider (HTTP 401 with error unknown, "OAuth token revoked" with error rate_limit
    // after a rejected window, authentication_failed with a text that does not name it, a 401 only in errors or the revoked token in
    // the result) is reported once, even with a generic result, and is never a limit. The limit of the rejected window stays a limit.
    [Theory]
    [InlineData("auth-unknown", false)]
    [InlineData("auth-after-limit", true)]
    [InlineData("auth-failed", false)]
    [InlineData("auth-errors", false)]
    [InlineData("auth-result", false)]
    // Two envelopes "HTTP 401 OAuth token revoked" with error rate_limit and no rejected window: the repeated envelope is the same
    // credential refusal, classified before the deduplication, never a limit that saturates the account.
    [InlineData("auth-revoked-twice", false)]
    public async Task CredentialRefusalIsReportedOnceEvenWithAGenericResultAndAfterALimit(string scenario, bool limitToo)
    {
        using var conta = new ContaComResetPreso();
        var limite = conta.Limite(AgentKind.Claude);
        var recusas = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, ProviderError: message =>
        {
            recusas.Enqueue(message);
            limite.Recusa(message);
        }));

        await driver.StartTurnAsync(scenario);
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        var completed = await NextOfTypeAsync<TurnCompletedEvent>(events);

        Assert.Equal(AgentTurnOutcome.Failed, completed.Outcome);
        Assert.Single(recusas, Dante.Application.Execucoes.ErroDeCredencialDoProvedor.Parece);
        Assert.DoesNotContain(recusas, r => Dante.Application.Execucoes.ErroDeCredencialDoProvedor.Parece(r) &&
                                            Dante.Application.Execucoes.ErroDeLimiteDoProvedor.Parece(r));
        Assert.True(limite.CredencialRecusada(completed.Error));
        Assert.Equal(limitToo, recusas.Any(Dante.Application.Execucoes.ErroDeLimiteDoProvedor.Parece));
        Assert.Equal(limitToo, limite.Erro is not null);
    }

    // #511 (AD-168): a 401 and a 429 in the same text are two signals, classified and deduplicated on their own: one credential
    // refusal and one limit, so the account records the saturation and the step its credential refusal. Neither hides the other,
    // the limit's refusal never carries the credential's text, and a limit already reported by a rejected window is not repeated.
    [Theory]
    [InlineData("auth-limit-mixed-errors")]
    [InlineData("auth-limit-mixed-assistant")]
    [InlineData("auth-limit-mixed-after-limit")]
    public async Task CredentialAndLimitInTheSameTextAreBothReportedOnce(string scenario)
    {
        using var conta = new ContaComResetPreso();
        var limite = conta.Limite(AgentKind.Claude);
        var recusas = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, ProviderError: message =>
        {
            recusas.Enqueue(message);
            limite.Recusa(message);
        }));

        await driver.StartTurnAsync(scenario);
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        var completed = await NextOfTypeAsync<TurnCompletedEvent>(events);

        Assert.Equal(AgentTurnOutcome.Failed, completed.Outcome);
        Assert.Single(recusas, Dante.Application.Execucoes.ErroDeCredencialDoProvedor.Parece);
        Assert.Single(recusas, Dante.Application.Execucoes.ErroDeLimiteDoProvedor.Parece);
        Assert.DoesNotContain(recusas, r => Dante.Application.Execucoes.ErroDeCredencialDoProvedor.Parece(r) &&
                                            Dante.Application.Execucoes.ErroDeLimiteDoProvedor.Parece(r));
        Assert.True(limite.CredencialRecusada(completed.Error));
        Assert.NotNull(limite.Erro);
        Assert.NotNull(conta.RecusaImediata(AgentKind.Claude));
    }

    // #511 (AD-168): the real limit signals keep their outcome: no credential refusal is reported for them.
    [Theory]
    [InlineData("limit")]
    [InlineData("limit-errors")]
    public async Task RealLimitIsNotACredentialRefusal(string scenario)
    {
        using var conta = new ContaComResetPreso();
        var limite = conta.Limite(AgentKind.Claude);
        var recusas = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, ProviderError: message =>
        {
            recusas.Enqueue(message);
            limite.Recusa(message);
        }));

        await driver.StartTurnAsync(scenario);
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        var completed = await NextOfTypeAsync<TurnCompletedEvent>(events);

        Assert.True(Dante.Application.Execucoes.ErroDeLimiteDoProvedor.Parece(Assert.Single(recusas)));
        Assert.NotNull(limite.Erro);
        Assert.False(limite.CredencialRecusada(completed.Error));
    }

    // #403 (AD-133): allowed states of rate_limit_event are not refusals: the account stays open and the turn completes.
    [Fact]
    public async Task AllowedRateLimitStatesDoNotCloseTheAccount()
    {
        using var conta = new ContaComResetPreso();
        var limite = conta.Limite(AgentKind.Claude);
        var recusas = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var driver = new ClaudeSessionDriver(new ProbeLauncher());
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, ProviderError: message =>
        {
            recusas.Enqueue(message);
            limite.Recusa(message);
        }));

        await driver.StartTurnAsync("rate-warning");
        await using var events = driver.ReadEventsAsync().GetAsyncEnumerator();
        Assert.Equal(AgentTurnOutcome.Completed, (await NextOfTypeAsync<TurnCompletedEvent>(events)).Outcome);
        Assert.Empty(recusas);
        Assert.Null(conta.RecusaImediata(AgentKind.Claude));
        Assert.Equal(0, conta.Leituras);
    }

    private static async Task RecusadaAsync(ContaComResetPreso conta)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (conta.RecusaImediata(AgentKind.Claude) is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "A conta seguiu admitindo depois do limite.");
            await Task.Delay(20);
        }
    }

    private static async Task<AgentSession> StartSessionAsync(ClaudeSessionDriver driver)
    {
        var session = new AgentSession("S000001", AgentKind.Claude, Owner,
            JobExecutionContext.General(AppContext.BaseDirectory), driver.Capabilities, new SessionIdGenerator());
        session.MarkStarted(await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory)));
        return session;
    }

    private static async Task<AgentEvent> NextAsync(IAsyncEnumerator<AgentEvent> events)
    {
        Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(Timeout), "The event stream ended.");
        return events.Current;
    }

    private static async Task<T> NextOfTypeAsync<T>(IAsyncEnumerator<AgentEvent> events) where T : AgentEvent
    {
        while (true)
        {
            if (await NextAsync(events) is T match)
            {
                return match;
            }
        }
    }

    // Events up to and including the TurnCompletedEvent.
    // #224: tool servers go to the CLI as --mcp-config (kept with --strict-mcp-config in General Mode); read-only tools
    // are pre-allowed, every other tool keeps going through the permission mode and can_use_tool.
    [Fact]
    public async Task ToolServersBecomeMcpConfigAndOnlyReadOnlyToolsArePreAllowed()
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, IsGeneral: true, ToolServers:
        [
            new AgentToolServer("dante_planilhas", "/usr/bin/dante", ["--mcp-planilhas"],
                new Dictionary<string, string> { ["HOME"] = "/home/x" }, ["ler_intervalo", "buscar_na_planilha"])
        ]));
        var arguments = Assert.Single(launcher.Requests).Arguments.ToList();
        Assert.Contains("--strict-mcp-config", arguments);
        var server = System.Text.Json.Nodes.JsonNode.Parse(arguments[arguments.IndexOf("--mcp-config") + 1])!["mcpServers"]!["dante_planilhas"]!;
        Assert.Equal("""{"type":"stdio","command":"/usr/bin/dante","args":["--mcp-planilhas"],"env":{"HOME":"/home/x"}}""",
            server.ToJsonString());
        Assert.Equal("mcp__dante_planilhas__ler_intervalo,mcp__dante_planilhas__buscar_na_planilha",
            arguments[arguments.IndexOf("--allowedTools") + 1]);

        var semFerramentas = new ProbeLauncher();
        await using var outro = new ClaudeSessionDriver(semFerramentas);
        await outro.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory));
        Assert.DoesNotContain("--mcp-config", Assert.Single(semFerramentas.Requests).Arguments);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HarnessReconheceBrainInternoComESemFerramentas(bool disponivel, bool geral)
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);
        IReadOnlyList<AgentToolServer> servidores = disponivel
            ? [new("dante_brain", "/usr/bin/dante", ["--mcp-brain", "--pipe", "dante-brain-test"], new Dictionary<string, string>(), ["brain_obter_escopo"])] : [];
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, IsGeneral: geral, ToolServers: servidores));
        var args = Assert.Single(launcher.Requests).Arguments.ToList();
        var contrato = args[args.IndexOf("--append-system-prompt") + 1];
        Assert.Contains("capacidade interna", contrato);
        Assert.Contains("Nunca procure o Brain em plugins", contrato);
        Assert.Contains("brain_capturar_conhecimento", contrato);
        Assert.Contains(disponivel ? "foi disponibilizado" : "indisponível nesta sessão", contrato);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HarnessDescobrePlanilhasSemBrain(bool disponivel)
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);
        IReadOnlyList<AgentToolServer> servers = disponivel
            ? [new("dante_planilhas", "/usr/bin/dante", ["--mcp-planilhas"], new Dictionary<string,string>(), ["ler_intervalo"])] : [];
        await driver.StartAsync(new(AppContext.BaseDirectory, IsGeneral: true, ToolServers: servers));
        var args = Assert.Single(launcher.Requests).Arguments.ToList();
        var contrato = args[args.IndexOf("--append-system-prompt") + 1];
        Assert.Contains("frases curtas e naturais", contrato);
        Assert.Contains(disponivel ? "mesmo sem a palavra planilha" : "planilhas não foi disponibilizada", contrato);
        Assert.Contains("indisponível nesta sessão", contrato);
    }

    [Fact]
    public async Task BrainEPlanilhasCoexistemSemCredenciaisNaConfiguracao()
    {
        var launcher = new ProbeLauncher();
        await using var driver = new ClaudeSessionDriver(launcher);
        await driver.StartAsync(new AgentSessionStartOptions(AppContext.BaseDirectory, IsGeneral: true, ToolServers:
        [
            new("dante_planilhas", "/usr/bin/dante", ["--mcp-planilhas"], new Dictionary<string,string>(), ["ler_intervalo"]),
            new("dante_brain", "/usr/bin/dante", ["--mcp-brain", "--pipe", "dante-brain-session"], new Dictionary<string,string>(), ["brain_obter_escopo"])
        ]));
        var args = string.Join(' ', Assert.Single(launcher.Requests).Arguments);
        Assert.Contains("dante_planilhas", args); Assert.Contains("dante_brain", args);
        Assert.Contains("--mcp-brain", args); Assert.DoesNotContain("ConnectionStrings", args);
        var argumentos = Assert.Single(launcher.Requests).Arguments.ToList();
        Assert.DoesNotContain("brain_confirmar_candidato", argumentos[argumentos.IndexOf("--allowedTools") + 1]);
    }

    private static async Task<List<AgentEvent>> ReadTurnAsync(IAsyncEnumerator<AgentEvent> events)
    {
        var turn = new List<AgentEvent>();
        do
        {
            turn.Add(await NextAsync(events));
        } while (turn[^1] is not TurnCompletedEvent);

        return turn;
    }

    private static async Task<List<AgentEvent>> ReadToEndAsync(ClaudeSessionDriver driver)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var all = new List<AgentEvent>();
        await foreach (var agentEvent in driver.ReadEventsAsync(cts.Token))
        {
            all.Add(agentEvent);
        }

        return all;
    }

    private static bool HasExited(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static async Task WaitUntilExitedAsync(int processId)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!HasExited(processId))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Process {processId} is still running.");
            await Task.Delay(100);
        }
    }

    // Runs FakeClaude through the real launcher: the driver's arguments reach the probe after the scenario flags.
    private sealed class ProbeLauncher(params string[] probeArguments) : IInteractiveAgentProcessLauncher
    {
        private static readonly string ProbeAssembly = typeof(ProbeMarker).Assembly.Location;
        private static readonly string RuntimeConfig =
            Path.Combine(AppContext.BaseDirectory, "Dante.Tests.runtimeconfig.json");
        private readonly InteractiveAgentProcessLauncher inner = new(new DotnetResolver(), new OpcoesContencaoAgentes { Modo = ModoContencaoAgentes.Compatibilidade });

        public List<AgentProcessRequest> Requests { get; } = [];

        public List<InteractiveAgentProcess> Started { get; } = [];

        public async Task<InteractiveAgentProcess> StartAsync(
            AgentProcessRequest request,
            Func<string, string>? redactOutput = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var process = await inner.StartAsync(request with
            {
                Arguments = ["exec", "--runtimeconfig", RuntimeConfig, ProbeAssembly, "fake-claude",
                    .. probeArguments, .. request.Arguments]
            }, redactOutput, cancellationToken);
            Started.Add(process);
            return process;
        }
    }

    private sealed class DotnetResolver : IAgentExecutableResolver
    {
        public string? Resolve(AgentKind agent)
        {
            var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            return (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(directory => Path.Combine(directory, name))
                .FirstOrDefault(File.Exists)
                   ?? throw new FileNotFoundException("dotnet host must be on PATH to run process tests.");
        }
    }
}

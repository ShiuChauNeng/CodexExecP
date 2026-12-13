using System.Text.Json;
using CodexClient.Acceptance;
using CodexClient.AppServer;
using CodexClient.AppServer.Workflows;
using CodexClient.AppServer.Workflows.ConsoleUI;

internal static class AcceptanceInterventionChecks
{
    /// <summary>
    /// 驗證補查上限後的人工選擇、豁免效力、回饋、限制及取消。
    /// </summary>
    internal static async Task<int> RunAsync(string workspace)
    {
        int passed = 0;
        await Check("the default still stops at the original limit without asking", async () =>
        {
            var client = new Client();
            var result = await Workflow(client, (_, _) => throw new Exception("Unexpected input."))
                .Add(new("Implement", "[implement]"))
                .Add(new AppServerAcceptanceStep("Review", "[review]") { RetryStep = "Implement" })
                .Add(new("Style", "[style]")).RunAsync();
            Assert(!result.Succeeded && client.Reviews == 3 && result.Steps.Count == 4 && result.Error is null);
        });
        await Check("waiving keeps Inconclusive and permits the final guard without claiming a pass", async () =>
        {
            var client = new Client();
            int inputs = 0;
            var result = await Workflow(client, (request, _) =>
            {
                inputs++;
                Assert(request.InconclusiveResult?.InconclusiveCount == 3 && request.ReturnStepNames.SequenceEqual(["Implement"]));
                return Answer("3", "This environment is outside the release scope.");
            }).Add(new("Implement", "[implement]")).Add(Review(2)).Add(new("Style", "[style]")).RunAsync();
            var waived = result.Steps[3];
            Assert(result.Succeeded && inputs == 1 && client.Reviews == 3 && result.Steps.Count == 5);
            Assert(waived.AcceptanceDecision == AcceptanceDecision.Inconclusive && waived.Accepted && waived.Intervention?.Action == AcceptanceInterventionAction.Waive);
            Assert(waived.Intervention!.ConfirmedAt != default && waived.FailureCount == 0 && waived.InconclusiveCount == 3);
            Assert(ConsoleWorkflowResultReporter.GetStatus(waived).Text == "[已豁免]");
            Assert(Render(result).Contains("執行結果：完成但有警告") && Render(result).Contains("已豁免 1 個"));
            Assert(Render(result).Contains(waived.Intervention.Reason));
        });
        await Check("one manual recheck receives the instruction on the same thread", async () =>
        {
            var client = new Client { Status = attempt => attempt == 4 ? AcceptanceCheckStatus.Passed : AcceptanceCheckStatus.NotEvaluated };
            int inputs = 0;
            var result = await Workflow(client, (_, _) => { inputs++; return Answer("1", "Inspect the actual console rather than the service log."); })
                .Add(new("Implement", "[implement]")).Add(Review(2)).RunAsync();
            Assert(result.Succeeded && inputs == 1 && client.Reviews == 4);
            Assert(client.Calls.Last().Prompt.Contains("Inspect the actual console"));
            Assert(client.Calls.Skip(1).Select(call => call.Thread).Distinct().Count() == 1);
            Assert(result.Steps.Last().InconclusiveCount == 3 && result.Steps.Last().Intervention is null);
        });
        await Check("a still-inconclusive manual retry asks again without resetting counters", async () =>
        {
            var client = new Client();
            int inputs = 0;
            var result = await Workflow(client, (_, _) => ++inputs == 1 ? Answer("1", "Check another source.") : Answer("4", "Stop here."))
                .Add(new("Implement", "[implement]")).Add(Review()).RunAsync();
            Assert(Render(result).Contains("執行結果：已中止"));
            Assert(!result.Succeeded && inputs == 2 && client.Reviews == 2 && result.Steps.Last().InconclusiveCount == 2);
            Assert(result.Steps[1].Intervention?.Action == AcceptanceInterventionAction.RetryAcceptance && result.StopReason!.Contains("Stop here."));
        });
        await Check("returning to an earlier step carries instructions and retains its own thread", async () =>
        {
            var client = new Client { Status = attempt => attempt == 2 ? AcceptanceCheckStatus.Passed : AcceptanceCheckStatus.NotEvaluated };
            var result = await Workflow(client, (_, _) => Answer("2", "Add the missing observation point.", "Implement"))
                .Add(new("Implement", "[implement]")).Add(Review()).Add(new("Style", "[style]")).RunAsync();
            Assert(result.Succeeded && result.Steps.Select(step => step.Name).SequenceEqual(["Implement", "Review", "Implement", "Review", "Style"]));
            Assert(client.Calls[0].Thread == client.Calls[2].Thread && client.Calls[2].Prompt.Contains("Add the missing observation point."));
            Assert(!client.Calls[2].Prompt.Contains("不修改實作") && !client.Calls[2].Prompt.Contains("[implement]"));
        });
        await Check("skipped steps cannot be selected even by a custom callback", async () =>
        {
            var result = await Workflow(new Client(), (request, _) =>
            {
                Assert(request.ReturnStepNames.SequenceEqual(["Implement"]));
                return Answer("2", "Retry skipped work", "Skipped");
            }).Add(new AppServerWorkflowStep("Implement", "implement") { NextStep = _ => "Review" })
                .Add(new("Skipped", "skipped")).Add(Review()).RunAsync();
            Assert(!result.Succeeded && result.Error is ArgumentException && result.Steps.Count == 2);
        });
        await Check("invalid choices, missing waiver reasons and nonpreceding targets stop safely", async () =>
        {
            string[][] invalid = [["9", "reason", ""], ["3", "", ""], ["2", "fix", "Missing"],
                ["2", "fix", "Review"], ["2", "fix", "Style"], ["3"]];
            foreach (var answers in invalid)
            {
                var client = new Client();
                var result = await Workflow(client, (_, _) => Task.FromResult<IReadOnlyList<string>>(answers))
                    .Add(new("Implement", "[implement]")).Add(Review()).Add(new("Style", "[style]")).RunAsync();
                Assert(!result.Succeeded && result.Error is ArgumentException && client.Reviews == 1);
                Assert(result.Steps.Last().Intervention is null && !result.Steps.Last().Accepted);
            }
        });
        await Check("input timeout and callback exceptions cannot waive acceptance", async () =>
        {
            var never = new TaskCompletionSource<IReadOnlyList<string>>();
            var result = await Workflow(new Client(), (_, _) => never.Task)
                .Add(new("Implement", "[implement]")).Add(Review(inputTimeout: TimeSpan.FromMilliseconds(50))).RunAsync();
            Assert(!result.Succeeded && result.Error is TimeoutException && result.Steps.Last().Intervention is null);
            var failed = await Workflow(new Client(), (_, _) => throw new IOException("Input unavailable"))
                .Add(new("Implement", "[implement]")).Add(Review()).RunAsync();
            Assert(!failed.Succeeded && failed.Error is IOException && !failed.Steps.Last().Accepted);
            var overall = await Workflow(new Client(), (_, _) => never.Task)
                .Add(new("Implement", "[implement]")).Add(Review(timeout: TimeSpan.FromMilliseconds(100))).RunAsync();
            Assert(!overall.Succeeded && overall.Error is TimeoutException);
        });
        await Check("external cancellation while selecting a resolution remains cancellation", async () =>
        {
            using var cancellation = new CancellationTokenSource();
            var workflow = Workflow(new Client(), (_, _) =>
            {
                cancellation.Cancel();
                return Answer("3", "Must not be applied.");
            }).Add(new("Implement", "[implement]")).Add(Review());
            try
            {
                await workflow.RunAsync(cancellation.Token);
                throw new Exception("Expected cancellation.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        });
        await Check("a later assessment does not inherit an earlier waiver", async () =>
        {
            var client = new Client();
            int inputs = 0;
            int visits = 0;
            var result = await Workflow(client, (_, _) => ++inputs == 1 ? Answer("3", "Waive this assessment only.") : Answer("4"))
                .Add(new("Implement", "[implement]")).Add(Review())
                .Add(new AppServerWorkflowStep("Route", "[route]") { NextStep = _ => ++visits == 1 ? "Review" : null }).RunAsync();
            Assert(Render(result).Contains("執行結果：已中止"));
            Assert(!result.Succeeded && inputs == 2 && result.Steps.Last().Intervention?.Action == AcceptanceInterventionAction.Stop);
            Assert(!result.Steps.Last().Accepted && result.Steps.Last().InconclusiveCount == 2);
        });
        await Check("each acceptance requires its own waiver and keeps its own inconclusive counter", async () =>
        {
            foreach (bool waiveBoth in new[] { false, true })
            {
                var result = await Workflow(new Client(), (request, _) => request.StepName == "ReviewA" || waiveBoth
                    ? Answer("3", $"Waive {request.StepName} only.") : Answer("4"))
                    .Add(new("Implement", "[implement]"))
                    .Add(new AppServerAcceptanceStep("ReviewA", "[review]")
                    {
                        RetryStep = "Implement", MaxInconclusiveRetries = 0, OnInconclusiveLimit = InconclusiveLimitAction.AskUser
                    })
                    .Add(new AppServerAcceptanceStep("ReviewB", "[review]")
                    {
                        RetryStep = "Implement", MaxInconclusiveRetries = 0, OnInconclusiveLimit = InconclusiveLimitAction.AskUser
                    }).RunAsync();
                Assert(result.Succeeded == waiveBoth && result.Steps.Skip(1).All(step => step.InconclusiveCount == 1));
                Assert(result.Steps[1].Accepted && result.Steps[2].Accepted == waiveBoth);
            }
        });
        await Check("product failures and StopOnIssues do not enter the inconclusive menu", async () =>
        {
            var client = new Client { Status = _ => AcceptanceCheckStatus.Failed };
            var result = await Workflow(client, (_, _) => throw new Exception("Unexpected input"))
                .Add(new("Implement", "[implement]")).Add(Review()).RunAsync();
            Assert(!result.Succeeded && client.Reviews == 3 && result.Steps.Last().FailureCount == 3);
            var issues = await Workflow(new Client { Issues = true }, (_, _) => throw new Exception("Unexpected input"))
                .Add(new("Implement", "[implement]"))
                .Add(new AppServerAcceptanceStep("Review", "[review]")
                {
                    RetryStep = "Implement", StopOnIssues = true, MaxInconclusiveRetries = 0,
                    OnInconclusiveLimit = InconclusiveLimitAction.AskUser
                }).RunAsync();
            Assert(!issues.Succeeded && issues.Error is null && issues.Steps.Last().InconclusiveCount == 0);
        });
        await Check("console numbers questions, lists missing evidence and supports back and numbered destinations", async () =>
        {
            var input = Console.In;
            var output = Console.Out;
            using var text = new StringWriter();
            try
            {
                Console.SetOut(text);
                var handler = new ConsoleWorkflowInputHandler { EnableNotifications = false };
                Console.SetIn(new StringReader(" A \nB\n"));
                var answers = await handler.AnswerAsync(new("Plan", "t", "1", "Details", ["First", "Second"]));
                Assert(answers.SequenceEqual([" A ", "B"]));
                Assert(text.ToString().Contains("[1/2] First") && text.ToString().Contains("[2/2] Second"));

                Console.SetIn(new StringReader("2\nDiscard\n0\n2\nFix\n9\n2\n4\n"));
                var client = new Client();
                var run = await Workflow(client, (request, _) => handler.AnswerAsync(request))
                    .Add(new("Plan", "plan")).Add(new("Implement", "[implement]"))
                    .Add(new AppServerAcceptanceStep("Review", "[review]")
                    {
                        RequiredCriterionIds = ["SPEC-001", "SPEC-002"], RetryStep = "Implement",
                        MaxInconclusiveRetries = 0, OnInconclusiveLimit = InconclusiveLimitAction.AskUser
                    }).RunAsync();
                Assert(run.Steps[2].Intervention is { TargetStep: "Implement", Reason: "Fix" });
                Assert(run.Steps[^1].Intervention?.Action == AcceptanceInterventionAction.Stop);
                Assert(text.ToString().Contains("[SPEC-001] 尚未確認：Evidence") &&
                    text.ToString().Contains("[SPEC-002] 未回報必要項目") && !text.ToString().Contains("review.md"));
            }
            finally
            {
                Console.SetIn(input);
                Console.SetOut(output);
            }
        });
        await Check("console validates choices, reasons and targets without changing ordinary answers", async () =>
        {
            var originalInput = Console.In;
            var originalOutput = Console.Out;
            using var output = new StringWriter();
            try
            {
                Console.SetOut(output);
                var handler = new ConsoleWorkflowInputHandler { EnableNotifications = false };
                var request = new AppServerWorkflowInputRequest("Review", "thread", "1", "Assessment details", ["Choose 1-4"])
                {
                    InconclusiveResult = new("Review", "thread", new("thread", "1", "Assessment"), null),
                    ReturnStepNames = ["Implement"]
                };
                Console.SetIn(new StringReader("bad\n2\nFix instructions\nMissing\nImplement\n"));
                var answers = await handler.AnswerAsync(request);
                Assert(answers.SequenceEqual(["2", "Fix instructions", "Implement"]));
                Console.SetIn(new StringReader("3\n\nWaiver reason\n"));
                Assert((await handler.AnswerAsync(request)).SequenceEqual(["3", "Waiver reason", ""]));
                Console.SetIn(new StringReader("2\n4\n"));
                Assert((await handler.AnswerAsync(request with { ReturnStepNames = [] })).SequenceEqual(["4", "", ""]));
            }
            finally
            {
                Console.SetIn(originalInput);
                Console.SetOut(originalOutput);
            }
        });
        return passed;

        /// <summary>
        /// 建立使用模擬 AI 與輸入回呼的 Workflow。
        /// </summary>
        AppServerWorkflow Workflow(Client client, Func<AppServerWorkflowInputRequest, CancellationToken, Task<IReadOnlyList<string>>> handler)
            => new(client, workspace, handler);

        /// <summary>
        /// 執行並累計案例。
        /// </summary>
        async Task Check(string name, Func<Task> run)
        {
            await run();
            passed++;
            Console.WriteLine($"PASS: acceptance intervention {name}");
        }
    }

    /// <summary>
    /// 建立選用人工處理的驗收設定。
    /// </summary>
    private static AppServerAcceptanceStep Review(int retries = 0, TimeSpan? inputTimeout = null, TimeSpan? timeout = null)
        => new("Review", "[review]")
        {
            RetryStep = "Implement", MaxInconclusiveRetries = retries, OnInconclusiveLimit = InconclusiveLimitAction.AskUser,
            InputTimeout = inputTimeout, Timeout = timeout
        };

    /// <summary>
    /// 包裝三欄人工回答。
    /// </summary>
    private static Task<IReadOnlyList<string>> Answer(string choice, string reason = "", string target = "")
        => Task.FromResult<IReadOnlyList<string>>([choice, reason, target]);

    /// <summary>
    /// 擷取最終報表。
    /// </summary>
    private static string Render(AppServerWorkflowResult result)
    {
        var original = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            new ConsoleWorkflowResultReporter().Report(result);
            return output.ToString();
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    /// <summary>
    /// 條件不符時停止測試。
    /// </summary>
    private static void Assert(bool condition)
    {
        if (!condition)
        {
            throw new Exception("Acceptance intervention assertion failed.");
        }
    }

    private sealed class Client : IAppServerClient
    {
        private int _threads;
        internal int Reviews { get; private set; }
        internal bool Issues { get; init; }
        internal Func<int, AcceptanceCheckStatus> Status { get; init; } = _ => AcceptanceCheckStatus.NotEvaluated;
        internal List<(string Thread, string Prompt)> Calls { get; } = [];

        /// <summary>
        /// 建立獨立的模擬 thread。
        /// </summary>
        public Task<string> StartThreadAsync(string workspaceRoot, CancellationToken cancellationToken = default)
            => Task.FromResult($"thread-{++_threads}");

        /// <summary>
        /// 依指定次數回傳無法判定或通過，不呼叫真實 AI。
        /// </summary>
        public Task<TurnResult> RunTurnAsync(string threadId, string prompt, JsonElement? outputSchema = null,
            AppServerOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((threadId, prompt));
            object? data = prompt.Contains("[review]")
                ? new AcceptanceResult([new("SPEC-001", Status(++Reviews), "Evidence not available in this environment.")], [], "review.md")
                : null;
            return Task.FromResult(new TurnResult(threadId, Calls.Count.ToString(), "completed", JsonSerializer.Serialize(new
            {
                state = "completed", message = "Current assessment", questions = Array.Empty<string>(),
                issues = Issues && data is not null ? new[] { "Unresolved issue" } : Array.Empty<string>(), data
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        }
    }
}

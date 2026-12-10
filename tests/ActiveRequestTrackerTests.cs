using Aiursoft.OllamaGateway.Services;

namespace Aiursoft.OllamaGateway.Tests;

[TestClass]
public class ActiveRequestTrackerTests
{
    [TestMethod]
    public void LiveSnapshot_ClearsAnswerOnArrivalAndKeepsLatestConcurrentAnswer()
    {
        var tracker = new ActiveRequestTracker();
        var first = tracker.BeginRequest("model", "first");
        first.Complete(true, answer: "old answer");
        Assert.AreEqual("old answer", tracker.GetSnapshot()["model"].LastAnswer);

        var older = tracker.BeginRequest("model", "older concurrent request");
        Assert.AreEqual(string.Empty, tracker.GetSnapshot()["model"].LastAnswer);
        var latest = tracker.BeginRequest("model", "latest request");
        latest.SetBackend(2, "latest-backend");
        older.SetBackend(1, "older-backend");
        Assert.AreEqual("latest-backend, older-backend", tracker.GetSnapshot()["model"].BackendModelName);
        latest.Complete(true, answer: "latest answer");
        Assert.AreEqual(string.Empty, tracker.GetSnapshot()["model"].LastAnswer);
        Assert.AreEqual("older-backend", tracker.GetSnapshot()["model"].BackendModelName);
        older.Complete(true, answer: "late old answer");

        var snapshot = tracker.GetSnapshot()["model"];
        Assert.AreEqual("latest answer", snapshot.LastAnswer);
        Assert.AreEqual("latest-backend", snapshot.BackendModelName);
        Assert.AreEqual("latest request", snapshot.LastFullQuestion);
        Assert.AreEqual(0, snapshot.ActiveCount);
        tracker.BeginRequest("model", "next request");
        Assert.AreEqual("latest answer", snapshot.LastAnswer, "Published snapshots must not mutate later.");
        Assert.AreEqual(string.Empty, tracker.GetSnapshot()["model"].LastAnswer);
    }

    [TestMethod]
    public void LiveSnapshot_QueuedConcurrentRequestDoesNotClearRunningBackendModel()
    {
        var tracker = new ActiveRequestTracker();
        var running = tracker.BeginRequest("aiursoft-background-jobs:latest", "req 1", "proart-server-ninja-localization");
        Assert.AreEqual(string.Empty, tracker.GetSnapshot()["aiursoft-background-jobs:latest"].BackendModelName);

        running.SetBackend(1, "Qwen3.8-27B");
        Assert.AreEqual("Qwen3.8-27B", tracker.GetSnapshot()["aiursoft-background-jobs:latest"].BackendModelName);

        // Second request enters while waiting for a concurrency slot: must NOT blank out the active backend.
        var queued = tracker.BeginRequest("aiursoft-background-jobs:latest", "req 2", "proart-server-ninja-localization");
        var whileQueued = tracker.GetSnapshot()["aiursoft-background-jobs:latest"];
        Assert.AreEqual(2, whileQueued.ActiveCount);
        Assert.AreEqual("Qwen3.8-27B", whileQueued.BackendModelName);

        // If the first request switches backend while the second is still queued, display updates immediately.
        running.SetBackend(2, "glm-5.3-flash-local");
        Assert.AreEqual("glm-5.3-flash-local", tracker.GetSnapshot()["aiursoft-background-jobs:latest"].BackendModelName);

        // Once the second request acquires the same backend, display deduplicates it.
        queued.SetBackend(2, "glm-5.3-flash-local");
        Assert.AreEqual("glm-5.3-flash-local", tracker.GetSnapshot()["aiursoft-background-jobs:latest"].BackendModelName);

        running.Complete(true, answer: "a1");
        Assert.AreEqual("glm-5.3-flash-local", tracker.GetSnapshot()["aiursoft-background-jobs:latest"].BackendModelName);

        queued.Complete(true, answer: "a2");
        var idle = tracker.GetSnapshot()["aiursoft-background-jobs:latest"];
        Assert.AreEqual(0, idle.ActiveCount);
        Assert.AreEqual("glm-5.3-flash-local", idle.BackendModelName);
    }

    [TestMethod]
    public void LiveSnapshot_DeduplicatesMultipleActiveBackendsAndRetainsLastBackendAfterQueuedCancellation()
    {
        var tracker = new ActiveRequestTracker();
        var first = tracker.BeginRequest("virtual", "first");
        first.SetBackend(1, "primary-model");

        var second = tracker.BeginRequest("virtual", "second");
        second.SetBackend(2, "fallback-model");

        var third = tracker.BeginRequest("virtual", "third");
        third.SetBackend(1, "primary-model");

        Assert.AreEqual("primary-model, fallback-model", tracker.GetSnapshot()["virtual"].BackendModelName);

        // A fourth request arrives and gets canceled in queue before acquiring any backend.
        var canceledInQueue = tracker.BeginRequest("virtual", "fourth");
        Assert.AreEqual("primary-model, fallback-model", tracker.GetSnapshot()["virtual"].BackendModelName);
        canceledInQueue.Complete(false, "Client canceled");
        Assert.AreEqual("primary-model, fallback-model", tracker.GetSnapshot()["virtual"].BackendModelName);

        first.Complete(true);
        Assert.AreEqual("fallback-model, primary-model", tracker.GetSnapshot()["virtual"].BackendModelName);

        third.Complete(true);
        Assert.AreEqual("fallback-model", tracker.GetSnapshot()["virtual"].BackendModelName);

        second.Complete(true);
        var idle = tracker.GetSnapshot()["virtual"];
        Assert.AreEqual(0, idle.ActiveCount);
        Assert.AreEqual("fallback-model", idle.BackendModelName);
    }

    [TestMethod]
    public void LiveSnapshot_ClearBackendRemovesOnlyThatRequestFromActiveBackends()
    {
        var tracker = new ActiveRequestTracker();
        var first = tracker.BeginRequest("virtual", "first");
        first.SetBackend(1, "model-a");

        var second = tracker.BeginRequest("virtual", "second");
        second.SetBackend(2, "model-b");

        first.ClearBackend();
        Assert.AreEqual("model-b", tracker.GetSnapshot()["virtual"].BackendModelName);

        second.ClearBackend();
        Assert.AreEqual(string.Empty, tracker.GetSnapshot()["virtual"].BackendModelName);

        first.SetBackend(3, "model-c");
        Assert.AreEqual("model-c", tracker.GetSnapshot()["virtual"].BackendModelName);

        first.Complete(true);
        second.Complete(false, "failed");
        Assert.AreEqual("model-c", tracker.GetSnapshot()["virtual"].BackendModelName);
    }

    [TestMethod]
    public void LiveSnapshot_FailedRequestShowsErrorAndNextArrivalClearsIt()
    {
        var tracker = new ActiveRequestTracker();
        tracker.BeginRequest("model", "request").Complete(false, "upstream unavailable");
        Assert.AreEqual("upstream unavailable", tracker.GetSnapshot()["model"].LastError);
        tracker.BeginRequest("model", "retry");
        Assert.AreEqual(string.Empty, tracker.GetSnapshot()["model"].LastError);
    }

    [TestMethod]
    public void TrackedRequest_MovesToActualBackendWithoutEndingVirtualRequest()
    {
        var tracker = new ActiveRequestTracker();
        var request = tracker.BeginRequest("virtual", "hello", "key");

        Assert.AreEqual(1, tracker.GetAll()["virtual"].ActiveCount);
        Assert.AreEqual(0, tracker.GetBusyPhysicalModels().Count);

        request.SetBackend(1, "primary");
        Assert.IsTrue(tracker.GetBusyPhysicalModels().Contains((1, "primary")));

        request.ClearBackend();
        Assert.AreEqual(1, tracker.GetAll()["virtual"].ActiveCount);
        Assert.AreEqual(0, tracker.GetBusyPhysicalModels().Count);

        request.SetBackend(2, "fallback");
        Assert.IsFalse(tracker.GetBusyPhysicalModels().Contains((1, "primary")));
        Assert.IsTrue(tracker.GetBusyPhysicalModels().Contains((2, "fallback")));

        request.Complete(true, answer: "done");

        Assert.AreEqual(0, tracker.GetAll()["virtual"].ActiveCount);
        Assert.AreEqual(0, tracker.GetBusyPhysicalModels().Count);
        var recent = tracker.GetRecentRequests();
        Assert.AreEqual(1, recent.Count);
        Assert.AreEqual("fallback", recent[0].BackendModelName);
        Assert.AreEqual("hello", recent[0].Question);
        Assert.AreEqual("key", recent[0].ApiKeyName);
        Assert.AreEqual("done", recent[0].Answer);
    }

    [TestMethod]
    public void TrackedRequests_OnSameVirtualModelKeepIndependentPhysicalCounts()
    {
        var tracker = new ActiveRequestTracker();
        var first = tracker.BeginRequest("virtual", "first");
        var second = tracker.BeginRequest("virtual", "second");
        first.SetBackend(1, "model-a");
        second.SetBackend(2, "model-b");

        first.Complete(true);

        Assert.AreEqual(1, tracker.GetAll()["virtual"].ActiveCount);
        Assert.IsFalse(tracker.GetBusyPhysicalModels().Contains((1, "model-a")));
        Assert.IsTrue(tracker.GetBusyPhysicalModels().Contains((2, "model-b")));

        second.Complete(true);
        Assert.AreEqual(0, tracker.GetAll()["virtual"].ActiveCount);
        Assert.AreEqual(0, tracker.GetBusyPhysicalModels().Count);
    }

    [TestMethod]
    public void TestStartAndEndRequest()
    {
        var tracker = new ActiveRequestTracker();
        var modelName = "test-model";
        var question = "hello";
        var providerId = 1;
        var backendModelName = "llama2";

        tracker.StartRequest(modelName, question, providerId, backendModelName);

        var all = tracker.GetAll();
        Assert.IsTrue(all.ContainsKey(modelName));
        Assert.AreEqual(1, all[modelName].ActiveCount);
        Assert.AreEqual(question, all[modelName].LastQuestion);
        Assert.AreEqual(backendModelName, all[modelName].BackendModelName);

        var busyPhysical = tracker.GetBusyPhysicalModels();
        Assert.AreEqual(1, busyPhysical.Count);
        Assert.IsTrue(busyPhysical.Contains((providerId, backendModelName)));

        tracker.EndRequest(modelName, providerId, backendModelName, true);

        Assert.AreEqual(0, all[modelName].ActiveCount);
        Assert.IsNotNull(all[modelName].LastCompletedAt);

        busyPhysical = tracker.GetBusyPhysicalModels();
        Assert.AreEqual(0, busyPhysical.Count);
    }

    [TestMethod]
    public void TestMultipleRequests()
    {
        var tracker = new ActiveRequestTracker();
        var modelName = "test-model";
        var providerId = 1;
        var backendModelName = "llama2";

        tracker.StartRequest(modelName, "q1", providerId, backendModelName);
        tracker.StartRequest(modelName, "q2", providerId, backendModelName);

        var all = tracker.GetAll();
        Assert.AreEqual(2, all[modelName].ActiveCount);

        var busyPhysical = tracker.GetBusyPhysicalModels();
        Assert.AreEqual(1, busyPhysical.Count);

        tracker.EndRequest(modelName, providerId, backendModelName, true);
        Assert.AreEqual(1, all[modelName].ActiveCount);

        busyPhysical = tracker.GetBusyPhysicalModels();
        Assert.AreEqual(1, busyPhysical.Count);

        tracker.EndRequest(modelName, providerId, backendModelName, true);
        Assert.AreEqual(0, all[modelName].ActiveCount);

        busyPhysical = tracker.GetBusyPhysicalModels();
        Assert.AreEqual(0, busyPhysical.Count);
    }

    [TestMethod]
    public void TestLongQuestionTruncation()
    {
        var tracker = new ActiveRequestTracker();
        var modelName = "test-model";
        var longQuestion = new string('a', 100);
        var providerId = 1;
        var backendModelName = "llama2";

        tracker.StartRequest(modelName, longQuestion, providerId, backendModelName);

        var all = tracker.GetAll();
        Assert.AreEqual(30, all[modelName].LastQuestion.Length);
        Assert.AreEqual(new string('a', 30), all[modelName].LastQuestion);
    }

    [TestMethod]
    public void TestApiKeyNameIsStored()
    {
        var tracker = new ActiveRequestTracker();
        var modelName = "test-model";
        var apiKeyName = "my-key";

        tracker.StartRequest(modelName, "hello", 1, "llama2", apiKeyName);

        var all = tracker.GetAll();
        Assert.AreEqual(apiKeyName, all[modelName].ApiKeyName);
    }

    [TestMethod]
    public void TestApiKeyNameDefaultsToEmpty()
    {
        var tracker = new ActiveRequestTracker();

        tracker.StartRequest("test-model", "hello", 1, "llama2");

        var all = tracker.GetAll();
        Assert.AreEqual("", all["test-model"].ApiKeyName);
    }

    [TestMethod]
    public void TestEndRequestStoresErrorMessage()
    {
        var tracker = new ActiveRequestTracker();
        var modelName = "test-model";
        var errorMessage = "System.TimeoutException: The request timed out.";

        tracker.StartRequest(modelName, "hello", 1, "llama2");
        tracker.EndRequest(modelName, 1, "llama2", false, errorMessage);

        var recent = tracker.GetRecentRequests();
        Assert.AreEqual(1, recent.Count);
        Assert.AreEqual("Failed", recent[0].Status);
        Assert.AreEqual(errorMessage, recent[0].ErrorMessage);
    }

    [TestMethod]
    public void TestEndRequestEmptyErrorMessageOnSuccess()
    {
        var tracker = new ActiveRequestTracker();

        tracker.StartRequest("test-model", "hello", 1, "llama2");
        tracker.EndRequest("test-model", 1, "llama2", true, "should be ignored");

        var recent = tracker.GetRecentRequests();
        Assert.AreEqual("Completed", recent[0].Status);
        Assert.AreEqual("should be ignored", recent[0].ErrorMessage);
    }

    [TestMethod]
    public void TestGetErrorSummaryExtractsFirstLine()
    {
        var answer = "System.OperationCanceledException: The operation was canceled.\n   at Foo.Bar()\n   at Baz.Qux()";
        var summary = ActiveRequestTracker.GetErrorSummary(answer);
        Assert.AreEqual("System.OperationCanceledException: The operation was canceled.", summary);
    }

    [TestMethod]
    public void TestGetErrorSummaryHandlesNull()
    {
        var summary = ActiveRequestTracker.GetErrorSummary(null);
        Assert.AreEqual("", summary);
    }

    [TestMethod]
    public void TestGetErrorSummaryHandlesEmpty()
    {
        var summary = ActiveRequestTracker.GetErrorSummary("");
        Assert.AreEqual("", summary);
    }

    [TestMethod]
    public void TestEndRequestStoresAnswer()
    {
        var tracker = new ActiveRequestTracker();
        var modelName = "test-model";
        var answer = "Hello, this is a successful response from the model.";

        tracker.StartRequest(modelName, "hello", 1, "llama2");
        tracker.EndRequest(modelName, 1, "llama2", true, "", answer);

        var recent = tracker.GetRecentRequests();
        Assert.AreEqual(1, recent.Count);
        Assert.AreEqual("Completed", recent[0].Status);
        Assert.AreEqual(answer, recent[0].Answer);
        Assert.AreEqual("", recent[0].ErrorMessage);
    }
}

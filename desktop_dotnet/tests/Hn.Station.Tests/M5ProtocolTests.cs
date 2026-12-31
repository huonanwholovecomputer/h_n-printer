using System.Text;
using System.Text.Json.Nodes;
using Hn.Station;

namespace Hn.Station.Tests;

public class M5ProtocolTests
{
    private const string StationId = "STATION-A-7f3c9d21";

    // ------------------------------------------------------------------ 词表

    [Fact]
    public void Vocabulary_MatchesPythonContract()
    {
        Assert.Equal(1, StationProtocol.Version);
        Assert.Equal("hn-station-v1", StationProtocol.Name);
        Assert.Equal(512, StationProtocol.FrameMaxBytes);
        Assert.Equal(30.0, StationProtocol.HeartbeatInterval);
        Assert.Equal(90.0, StationProtocol.HeartbeatTimeout);
        Assert.Equal(5000, StationProtocol.OutboxMaxEntries);
        Assert.Equal(60.0, StationProtocol.OutboxReplayInterval);
        Assert.Equal(3, StationProtocol.HttpRetryCount);
        Assert.Equal(int.MaxValue, StationProtocol.MaxSeq);
        Assert.Equal(3.0, StationProtocol.ClockSkewTolerance);

        Assert.Equal(new[] { "request", "response", "push" }.OrderBy(x => x), StationKinds.All.OrderBy(x => x));
        Assert.Equal(15, StationEvents.All.Count);
        Assert.Equal("station_to_cloud", StationEvents.DirectionFor(StationEvents.PrintSuccess));
        Assert.Equal("cloud_to_station", StationEvents.DirectionFor(StationEvents.PrintTask));
        Assert.Equal(12, StationEvents.StationToCloud.Count);
        Assert.Equal(3, StationEvents.CloudToStation.Count);
        Assert.Contains(StationEvents.PickupDone, StationEvents.StationToCloud);
        Assert.Contains(StationEvents.StationCommandAck, StationEvents.StationToCloud);
        Assert.Equal(8, StationEvents.RequiresBatch.Count);
        Assert.Contains(StationEvents.PrintSuccess, StationEvents.RequiresBatch);
        Assert.DoesNotContain(StationEvents.StationState, StationEvents.RequiresBatch);
        Assert.DoesNotContain(StationEvents.PickupDone, StationEvents.RequiresBatch);
        Assert.Equal("cloud_to_station", StationEvents.EventDirection(StationEvents.PrintTask));
        var ex = Assert.Throws<ProtocolException>(() => StationEvents.EventDirection("nope"));
        Assert.Equal(StationProtocolCodes.UnknownEvent, ex.Code);

        Assert.Equal(5, StationFaults.All.Count);
        Assert.Contains(StationFaults.CountMismatch, StationFaults.All);
        Assert.Equal(5, StationCommands.All.Count);
        Assert.Equal(15.0, StationCommands.Ttl[StationCommands.FlipConfirm]);
        Assert.Equal(60.0, StationCommands.Ttl[StationCommands.Pause]);
        Assert.Equal(60.0, StationCommands.Ttl[StationCommands.Resume]);
        Assert.Equal(86400.0, StationCommands.Ttl[StationCommands.PickupDone]);
        Assert.Equal(5.0, StationCommands.Ttl[StationCommands.QueryState]);
        Assert.Equal(new[] { StationCommands.PickupDone }, StationCommands.Queueable.ToArray());
    }

    [Fact]
    public void ErrorCodes_AndStageStatusTables()
    {
        Assert.Equal(10, StationErrorCodes.All.Count);
        Assert.Equal(403, StationErrorCodes.HttpStatusFor(StationErrorCodes.TokenInvalid));
        Assert.Equal(404, StationErrorCodes.HttpStatusFor(StationErrorCodes.StationNotFound));
        Assert.Equal(400, StationErrorCodes.HttpStatusFor(StationErrorCodes.CodeInvalid));
        Assert.Equal(409, StationErrorCodes.HttpStatusFor(StationErrorCodes.Expired));
        Assert.Equal(409, StationErrorCodes.HttpStatusFor(StationErrorCodes.ClockSkew));
        Assert.Equal(500, StationErrorCodes.HttpStatusFor("NOPE"));

        Assert.Equal(
            new[] { "", "downloading", "ready", "printing_pass1", "awaiting_flip", "printing_pass2", "printed" },
            StationStages.StageOrder);
        Assert.Equal(Enumerable.Range(0, 7), StationStages.StageOrder.Select(StationStages.StageRank));
        Assert.True(StationStages.PaperEmitted(StationStages.PrintingPass1));
        Assert.True(StationStages.PaperEmitted(StationStages.Printed));
        Assert.False(StationStages.PaperEmitted(StationStages.Ready));
        Assert.False(StationStages.PaperEmitted(""));
        Assert.False(StationStages.PaperEmitted("bogus"));
        var badStage = Assert.Throws<ProtocolException>(() => StationStages.StageRank("bogus"));
        Assert.Equal(StationProtocolCodes.BadMessage, badStage.Code);

        Assert.Equal(new[] { "done", "aborted" }.OrderBy(x => x), StationBatchStages.Terminal.OrderBy(x => x));
        Assert.Equal(3, StationBatchStages.InFlight.Count);
        Assert.Equal(6, StationBatchStages.All.Count);
        Assert.Equal(5, StationStatuses.All.Count);
        Assert.True(StationStatuses.AcceptsOrders(StationStatuses.Online));
        Assert.True(StationStatuses.AcceptsOrders(StationStatuses.Draining));
        Assert.False(StationStatuses.AcceptsOrders(StationStatuses.Paused));
        Assert.False(StationStatuses.AcceptsOrders(StationStatuses.Fault));
        Assert.False(StationStatuses.AcceptsOrders(StationStatuses.Offline));
        Assert.False(StationStatuses.AcceptsOrders("bogus"));
    }

    [Fact]
    public void ProtocolException_AsBody_AndVersionChecks()
    {
        var error = new ProtocolException(StationErrorCodes.CodeUsed, "取件码已用");
        Assert.Equal(StationErrorCodes.CodeUsed, error.Code);
        Assert.Equal("取件码已用", error.Message);
        var body = error.AsBody();
        Assert.False(body["success"]!.GetValue<bool>());
        Assert.Equal("CODE_USED", body["code"]!.GetValue<string>());
        Assert.Equal("取件码已用", body["message"]!.GetValue<string>());

        Assert.Equal(1, StationProtocol.CheckVersion(1));
        Assert.Equal(2, StationProtocol.CheckVersion(2));
        var strict = Assert.Throws<ProtocolException>(() => StationProtocol.CheckVersion(2, strict: true));
        Assert.Equal(StationProtocolCodes.UnsupportedVersion, strict.Code);
        var zero = Assert.Throws<ProtocolException>(() => StationProtocol.CheckVersion(0));
        Assert.Equal(StationProtocolCodes.UnsupportedVersion, zero.Code);
    }

    // ------------------------------------------------------------------ 标识 / 取件码 / 指纹

    [Fact]
    public void StationIds_AndPickupCodes()
    {
        var batch = StationIds.NewBatchId();
        Assert.True(StationIds.IsValidBatchId(batch));
        Assert.True(Guid.TryParseExact(batch, "D", out _));
        Assert.Equal(batch, StationIds.ValidateBatchId(batch));
        Assert.False(StationIds.IsValidBatchId(batch.ToUpperInvariant()));
        Assert.False(StationIds.IsValidBatchId("{" + batch + "}"));
        Assert.False(StationIds.IsValidBatchId(""));
        Assert.False(StationIds.IsValidBatchId("abc"));
        Assert.False(StationIds.IsValidBatchId(null));
        Assert.Equal(50, Enumerable.Range(0, 50).Select(_ => StationIds.NewBatchId()).Distinct().Count());
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationIds.ValidateBatchId("nope")).Code);

        Assert.True(StationIds.IsValidStationId("STATION-A-7f3c9d21"));
        Assert.True(StationIds.IsValidStationId("A"));
        Assert.False(StationIds.IsValidStationId("bad id"));
        Assert.False(StationIds.IsValidStationId("-bad"));
        Assert.False(StationIds.IsValidStationId(new string('a', 65)));
        Assert.True(StationIds.IsValidStationId(new string('a', 64)));
        Assert.False(StationIds.IsValidStationId(""));
        Assert.False(StationIds.IsValidStationId(null));
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationIds.ValidateStationId("bad id")).Code);

        Assert.True(StationIds.IsValidClientRequestId("order-2026-12-04-001"));
        Assert.True(StationIds.IsValidClientRequestId(StationIds.NewClientRequestId()));
        Assert.False(StationIds.IsValidClientRequestId(""));
        Assert.False(StationIds.IsValidClientRequestId(null));
        Assert.False(StationIds.IsValidClientRequestId(new string('x', 129)));
        Assert.False(StationIds.IsValidClientRequestId("a\nb"));
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationIds.ValidateClientRequestId("")).Code);

        var code = StationIds.NewPickupCode();
        Assert.Equal(6, code.Length);
        Assert.True(StationIds.IsValidPickupCode(code));
        Assert.True(StationIds.IsValidPickupCode("000123"));
        Assert.Equal("0123", StationIds.CodeLast4("000123"));
        Assert.False(StationIds.IsValidPickupCode("12345"));
        Assert.False(StationIds.IsValidPickupCode("1234567"));
        Assert.False(StationIds.IsValidPickupCode("12345a"));
        Assert.False(StationIds.IsValidPickupCode("１２３４５６"));
        Assert.False(StationIds.IsValidPickupCode(null));
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationIds.ValidatePickupCode("12345")).Code);

        // Python: hashlib.sha256(("station-salt:123456").encode()).hexdigest()
        const string expectedHash = "1554dcb04b87966af0a465f6ae56d6ce2b553390bcad2e16e2081ce7899eb496";
        Assert.Equal(expectedHash, StationIds.HashPickupCode("123456", "station-salt"));
        Assert.Equal(expectedHash, StationIds.HashPickupCode("123456", "station-salt").ToLowerInvariant());
        Assert.True(StationIds.VerifyPickupCode("123456", expectedHash, "station-salt"));
        Assert.True(StationIds.VerifyPickupCode("123456", expectedHash.ToUpperInvariant(), "station-salt"));
        Assert.False(StationIds.VerifyPickupCode("123456", expectedHash, "other-salt"));
        Assert.False(StationIds.VerifyPickupCode("123457", expectedHash, "station-salt"));
        Assert.False(StationIds.VerifyPickupCode("abc", expectedHash, "station-salt"));
        Assert.False(StationIds.VerifyPickupCode("123456", "", "station-salt"));
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationIds.HashPickupCode("12345", "salt")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationIds.HashPickupCode("123456", "")).Code);

        Assert.Equal($"task-1:{batch}", StationIds.TaskBatchKey("task-1", batch));
        Assert.Throws<ProtocolException>(() => StationIds.TaskBatchKey("", batch));
        Assert.Throws<ProtocolException>(() => StationIds.TaskBatchKey("task-1", "nope"));
        Assert.Throws<ArgumentOutOfRangeException>(() => StationIds.NewPickupCode(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => StationIds.NewPickupCode(13));
    }

    [Fact]
    public void Fingerprint_AndDeriveBatchId_MatchPythonVectors()
    {
        // Python protocol.payload_fingerprint({'b':2,'a':{'z':1,'y':'中'}})
        const string expectedFingerprint = "c028c5f51f2bac8e033733eca6efb61c103325fb5b48ad9d81d06fe8c7f983de";
        var json1 = (JsonObject)JsonNode.Parse("""{"b":2,"a":{"z":1,"y":"中"}}""")!;
        var json2 = (JsonObject)JsonNode.Parse("""{"a":{"y":"中","z":1},"b":2}""")!;
        Assert.Equal(expectedFingerprint, StationIds.PayloadFingerprint(json1));
        Assert.Equal(expectedFingerprint, StationIds.PayloadFingerprint(json2));
        Assert.Equal(expectedFingerprint, StationIds.PayloadFingerprint((JsonNode)json1));
        var json3 = (JsonObject)JsonNode.Parse("""{"a":{"y":"中","z":1},"b":3}""")!;
        Assert.NotEqual(expectedFingerprint, StationIds.PayloadFingerprint(json3));
        Assert.Throws<ProtocolException>(() => StationIds.PayloadFingerprint(new JsonArray(1, 2)));
        Assert.Throws<ProtocolException>(() => StationIds.PayloadFingerprint((JsonNode?)null));

        // Python: uuid.uuid5(uuid.NAMESPACE_URL, 'hn-station|STATION-T3-DRYRUN|ORD-1|501|abc123')
        const string expectedBatch = "1ae43d31-4c8d-595a-b208-78afd738115f";
        Assert.Equal(expectedBatch,
            StationIds.DeriveBatchId("STATION-T3-DRYRUN", "ORD-1", "501", "abc123"));
        Assert.Equal(expectedBatch,
            StationIds.DeriveBatchId("STATION-T3-DRYRUN", "ORD-1", "501", "abc123"));
        Assert.True(StationIds.IsValidBatchId(expectedBatch));
        Assert.NotEqual(expectedBatch, StationIds.DeriveBatchId("STATION-T3-DRYRUN", "ORD-2", "501", "abc123"));
        Assert.Throws<ProtocolException>(() => StationIds.DeriveBatchId("bad id", "ORD-1", "501", ""));
    }

    // ------------------------------------------------------------------ 重试

    [Fact]
    public void RetryPolicy_AndRetryState()
    {
        Assert.Equal(3, RetryPolicy.HttpRetry.MaxRetries);
        Assert.Equal(new[] { 1.0, 3.0, 6.0 }, RetryPolicy.HttpRetry.Delays());
        Assert.Equal(1.0, RetryPolicy.HttpRetry.Delay(1));
        Assert.Equal(3.0, RetryPolicy.HttpRetry.Delay(2));
        Assert.Equal(6.0, RetryPolicy.HttpRetry.Delay(3));
        Assert.True(RetryPolicy.HttpRetry.ShouldRetry(1));
        Assert.True(RetryPolicy.HttpRetry.ShouldRetry(3));
        Assert.False(RetryPolicy.HttpRetry.ShouldRetry(4));
        Assert.False(RetryPolicy.HttpRetry.ShouldRetry(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => RetryPolicy.HttpRetry.Delay(0));

        Assert.Null(RetryPolicy.PullBackoff.MaxRetries);
        Assert.Equal(new[] { 45.0, 67.5, 101.25, 151.875, 180.0 },
            new[] { 1, 2, 3, 4, 5 }.Select(RetryPolicy.PullBackoff.Delay).ToArray());
        Assert.Equal(180.0, RetryPolicy.PullBackoff.Delay(10));
        Assert.Equal(180.0, RetryPolicy.PullBackoff.Delay(50));
        Assert.True(RetryPolicy.PullBackoff.ShouldRetry(100));
        Assert.Equal(8, RetryPolicy.PullBackoff.Delays().Count);

        var state = new RetryState();
        Assert.False(state.Exhausted);
        Assert.Equal(1.0, state.RecordFailure()!.Value);
        Assert.Equal(1, state.Attempts);
        Assert.Equal(3.0, state.RecordFailure()!.Value);
        Assert.Equal(6.0, state.RecordFailure()!.Value);
        Assert.Null(state.RecordFailure());
        Assert.Equal(4, state.Attempts);
        Assert.True(state.Exhausted);
        state.Reset();
        Assert.Equal(0, state.Attempts);
        Assert.False(state.Exhausted);

        var pullState = new RetryState(RetryPolicy.PullBackoff);
        Assert.Equal(45.0, pullState.RecordFailure()!.Value);
        Assert.Equal(67.5, pullState.RecordFailure()!.Value);
        Assert.False(pullState.Exhausted);

        Assert.ThrowsAny<ArgumentException>(() => new RetryPolicy(MaxRetries: -1));
        Assert.ThrowsAny<ArgumentException>(() => new RetryPolicy(BaseDelay: 0));
        Assert.ThrowsAny<ArgumentException>(() => new RetryPolicy(Factor: 0.5));
        Assert.ThrowsAny<ArgumentException>(() => new RetryPolicy(MaxDelay: 0.5));
        Assert.Empty(new RetryPolicy(MaxRetries: 0).Delays());
    }

    // ------------------------------------------------------------------ 消息 / 编解码

    [Fact]
    public void Message_Builders_EnvelopeAndResponse()
    {
        var batch = StationIds.NewBatchId();
        var cmdId = StationIds.NewCommandId();
        var req = ProtocolMessages.BuildRequest(
            StationEvents.StationCommand,
            data: new JsonObject { ["cmd_id"] = cmdId, ["type"] = StationCommands.FlipConfirm },
            batchId: batch,
            stationId: StationId);
        Assert.Equal(StationKinds.Request, req.Kind);
        Assert.Equal(1, req.Version);
        Assert.True(StationIds.IsValidBatchId(req.MessageId));
        Assert.Equal(batch, req.BatchId);
        Assert.Equal(StationId, req.StationId);
        Assert.True(req.Ts > 1_700_000_000);
        Assert.Equal(StationEvents.DirCloudToStation, req.Direction);

        var resp = ProtocolMessages.BuildResponse(req, data: new JsonObject { ["executed"] = true });
        Assert.Equal(StationKinds.Response, resp.Kind);
        Assert.Equal(StationEvents.StationCommandAck, resp.Type);
        Assert.Equal(req.MessageId, resp.Ref);
        Assert.Equal(batch, resp.BatchId);
        Assert.Equal(StationId, resp.StationId);
        Assert.True(resp.Data["success"]!.GetValue<bool>());
        Assert.True(resp.Data["executed"]!.GetValue<bool>());
        Assert.False(resp.Data.ContainsKey("code"));

        var fail = ProtocolMessages.BuildResponse(
            req, ok: false, code: StationErrorCodes.StationPaused, message: "站点暂停");
        Assert.False(fail.Data["success"]!.GetValue<bool>());
        Assert.Equal(StationErrorCodes.StationPaused, fail.Data["code"]!.GetValue<string>());
        Assert.Equal("站点暂停", fail.Data["message"]!.GetValue<string>());

        var errResp = ProtocolMessages.BuildErrorResponse(
            StationEvents.StationCommand, req.MessageId, StationErrorCodes.Expired, "过期");
        Assert.Equal(StationEvents.StationCommandAck, errResp.Type);
        Assert.Equal(StationKinds.Response, errResp.Kind);
        Assert.False(errResp.Data["success"]!.GetValue<bool>());
        Assert.Equal(StationErrorCodes.Expired, errResp.Data["code"]!.GetValue<string>());

        var push = ProtocolMessages.BuildPush(
            StationEvents.StationState,
            data: new JsonObject { ["paused"] = false },
            stationId: StationId);
        Assert.Equal(StationKinds.Push, push.Kind);
        Assert.Equal(StationId, push.StationId);
        Assert.Equal("", push.BatchId);
        Assert.Equal(StationProtocol.Version, push.Version);
        Assert.NotNull(push.MessageId);
        var json = push.ToJsonObject();
        Assert.False(json.ContainsKey("ref"));
        Assert.False(json.ContainsKey("batch_id"));
        Assert.Equal(StationProtocol.Version, json["v"]!.GetValue<int>());
        Assert.Equal("push", json["kind"]!.GetValue<string>());
        Assert.Equal(StationEvents.StationState, json["t"]!.GetValue<string>());
        Assert.True(json.ContainsKey("data"));
        Assert.True(json.ContainsKey("id"));
        Assert.True(json.ContainsKey("ts"));
        Assert.Single(json.DataAsObject());
    }

    [Fact]
    public void Message_BuilderErrors_AndResponseInheritance()
    {
        var batch = StationIds.NewBatchId();
        var req = ProtocolMessages.BuildRequest(
            StationEvents.StationCommand,
            data: new JsonObject { ["cmd_id"] = StationIds.NewCommandId(), ["type"] = StationCommands.QueryState },
            batchId: batch,
            stationId: StationId);

        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => ProtocolMessages.BuildResponse(req, ok: false)).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => ProtocolMessages.BuildResponse(req, ok: false, code: "NOPE")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.BuildResponse(req, data: new JsonObject { ["success"] = false })).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.BuildResponse("", "")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => ProtocolMessages.BuildMessage("")).Code);

        var plain = ProtocolMessages.BuildResponse(StationEvents.StationCommand, "external-request-id");
        Assert.Equal(StationEvents.StationCommandAck, plain.Type);
        Assert.Equal("external-request-id", plain.Ref);
        Assert.Equal("", plain.BatchId);
        Assert.Equal("", plain.StationId);

        var withTs = ProtocolMessages.BuildPush(
            StationEvents.StationState, ts: 1764820000, messageId: "fixed-id", stationId: StationId);
        Assert.Equal(1764820000d, withTs.Ts);
        Assert.Equal("fixed-id", withTs.MessageId);
        var fromId = ProtocolMessages.BuildResponse(
            new StationMessage { Type = StationEvents.StationCommand, MessageId = "req-id", BatchId = batch, StationId = StationId });
        Assert.Equal("req-id", fromId.Ref);
        Assert.Equal(batch, fromId.BatchId);
        Assert.Equal(StationId, fromId.StationId);

        Assert.Same(req, ProtocolMessages.ValidateMessage(req));
    }

    [Fact]
    public void Message_Serialization_RoundTripAndErrors()
    {
        var batch = StationIds.NewBatchId();
        var msg = ProtocolMessages.BuildPush(
            StationEvents.Pass1Done,
            data: new JsonObject
            {
                ["task_ids"] = new JsonArray("t1", "t2"),
                ["sheets"] = 25,
                ["detail"] = "第 1 趟出完",
            },
            batchId: batch,
            stationId: StationId,
            ts: 1764820000);
        var text = StationProtocolCodec.Encode(msg);
        Assert.Contains("第 1 趟出完", text);
        Assert.DoesNotContain("\\u", text);
        Assert.DoesNotContain(", ", text);
        Assert.DoesNotContain("\": ", text);
        Assert.StartsWith("{\"v\":1,\"kind\":\"push\",\"t\":\"pass1_done\"", text, StringComparison.Ordinal);

        var back = StationProtocolCodec.DecodeMessage(text);
        Assert.Equal("pass1_done", back.Type);
        Assert.Equal(batch, back.BatchId);
        Assert.Equal(StationId, back.StationId);
        Assert.Equal(msg.MessageId, back.MessageId);
        Assert.Equal(1764820000d, back.Ts);
        Assert.Equal("第 1 趟出完", back.Data["detail"]!.GetValue<string>());
        Assert.Equal(2, back.Data["task_ids"]!.AsArray().Count);
        Assert.Equal("t2", back.Data["task_ids"]![1]!.GetValue<string>());

        var bytes = StationProtocolCodec.EncodeBytes(msg);
        Assert.Equal(text, Encoding.UTF8.GetString(bytes));
        var fromBytes = StationProtocolCodec.DecodeMessage(bytes);
        Assert.Equal(msg.MessageId, fromBytes.MessageId);
        Assert.True(StationProtocolCodec.TryDecodeMessage(text, out var tryMsg));
        Assert.NotNull(tryMsg);
        Assert.True(StationProtocolCodec.TryDecodeMessage(bytes, out var tryBytes));
        Assert.NotNull(tryBytes);
        Assert.False(StationProtocolCodec.TryDecodeMessage("not json", out var failed));
        Assert.Null(failed);

        // BOM
        var withBom = "\uFEFF" + text;
        Assert.Equal(msg.MessageId, StationProtocolCodec.DecodeMessage(withBom).MessageId);
        Assert.Equal(msg.MessageId, StationProtocolCodec.DecodeMessage(Encoding.UTF8.GetPreamble().Concat(bytes).ToArray()).MessageId);

        // 错误路径
        Assert.Equal(StationProtocolCodes.MalformedJson,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.DecodeMessage("not json")).Code);
        Assert.Equal(StationProtocolCodes.MalformedJson,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeMessage("{\"v\":1,\"t\":\"station_state\",\"data\":{\"x\":NaN}}")).Code);
        Assert.Equal(StationProtocolCodes.MalformedJson,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeMessage("{\"v\":1,\"t\":\"station_state\",\"data\":{\"x\":Infinity}}")).Code);
        Assert.Equal(StationProtocolCodes.BadEncoding,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeMessage(new byte[] { (byte)'{', 0xFF, (byte)'}' })).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.DecodeMessage("[1,2]")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.DecodeMessage((string)null!)).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.DecodeMessage((byte[])null!)).Code);
        Assert.Equal(StationProtocolCodes.FrameTooLarge,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.DecodeMessage(text, maxBytes: 10)).Code);
        Assert.Equal(StationProtocolCodes.FrameTooLarge,
            Assert.Throws<ProtocolException>(() => StationMessageValidation.ValidateMessage(msg, maxBytes: 10)).Code);
    }

    [Fact]
    public void Message_VersionCompat_ExtraAndValidation()
    {
        var v2 = StationProtocolCodec.DecodeMessage(
            "{\"v\":2,\"kind\":\"push\",\"t\":\"station_state\",\"data\":{}}");
        Assert.Equal(2, v2.Version);
        Assert.True(v2.IsNewerVersion);
        Assert.True(v2.ForwardCompatible);
        Assert.Equal(StationProtocolCodes.UnsupportedVersion,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeMessage("{\"v\":2,\"t\":\"station_state\"}", strict: true)).Code);

        var unknown = StationProtocolCodec.DecodeMessage(
            "{\"v\":1,\"kind\":\"push\",\"t\":\"future_event\",\"data\":{}}");
        Assert.Equal("future_event", unknown.Type);
        Assert.Null(unknown.Direction);
        Assert.True(unknown.ForwardCompatible);
        Assert.Equal(StationProtocolCodes.UnknownEvent,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeMessage("{\"v\":1,\"t\":\"future_event\"}", strict: true)).Code);

        var raw = "{\"v\":1,\"kind\":\"push\",\"t\":\"station_state\",\"station_id\":\"" + StationId +
                  "\",\"data\":{\"paused\":true},\"future_meta\":{\"x\":1},\"future_flag\":true}";
        var compat = StationProtocolCodec.DecodeMessage(raw);
        Assert.True(compat.HasUnknownFields);
        Assert.True(compat.ForwardCompatible);
        Assert.True(compat.Data["paused"]!.GetValue<bool>());
        Assert.Equal(1, compat.Extra["future_meta"]!["x"]!.GetValue<int>());
        Assert.True(compat.Extra["future_flag"]!.GetValue<bool>());
        var reencoded = StationProtocolCodec.Encode(compat);
        Assert.Contains("future_meta", reencoded);
        Assert.Contains("future_flag", reencoded);
        var again = StationProtocolCodec.DecodeMessage(reencoded);
        Assert.Equal(1, again.Extra["future_meta"]!["x"]!.GetValue<int>());

        // 保留字段不能进 extra
        var reserved = new StationMessage
        {
            Type = StationEvents.StationState,
            Extra = new JsonObject { ["v"] = 999, ["data"] = "hijack", ["future"] = 1 },
        };
        var obj = reserved.ToJsonObject();
        Assert.Equal(1, obj["v"]!.GetValue<int>());
        Assert.IsType<JsonObject>(obj["data"]);
        Assert.Equal(1, obj["future"]!.GetValue<int>());

        // 缺字段/类型错误
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"t\":\"station_state\"}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1.0,\"t\":\"station_state\"}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":\"1\",\"t\":\"station_state\"}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"\"}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"kind\":\"bogus\"}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"id\":123}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"ref\":null}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"ts\":true}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"seq\":-1}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"seq\":1.5}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"batch_id\":1}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"data\":[]}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"station_id\":\"bad id\"}").Validate(requireStationId: true)).Code);

        // data null / seq null 被接受
        var nulls = StationMessage.FromJson("{\"v\":1,\"t\":\"station_state\",\"seq\":null,\"data\":null}");
        Assert.Null(nulls.Seq);
        Assert.Empty(nulls.Data);

        var good = ProtocolMessages.BuildPush(
            StationEvents.Pass1Done,
            data: new JsonObject { ["sheets"] = 1 },
            batchId: StationIds.NewBatchId(),
            stationId: StationId);
        Assert.Same(good, StationMessageValidation.ValidateMessage(good));
        Assert.Same(good, StationMessageValidation.ValidateMessage(good, requireStationId: true));

        var noBatch = ProtocolMessages.BuildPush(
            StationEvents.Pass1Done, data: new JsonObject(), stationId: StationId);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessageValidation.ValidateMessage(noBatch)).Code);
        var badBatch = ProtocolMessages.BuildPush(
            StationEvents.Pass1Done, data: new JsonObject(), batchId: "not-a-uuid", stationId: StationId);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationMessageValidation.ValidateMessage(badBatch)).Code);
        var noStation = ProtocolMessages.BuildPush(
            StationEvents.StationState, data: new JsonObject(), batchId: StationIds.NewBatchId());
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() =>
                StationMessageValidation.ValidateMessage(noStation, requireStationId: true)).Code);
        var stateMsg = ProtocolMessages.BuildPush(StationEvents.StationState, data: new JsonObject());
        Assert.NotNull(StationMessageValidation.ValidateMessage(stateMsg));

        Assert.Equal(StationEvents.DirCloudToStation,
            ProtocolMessages.ValidateDirection(
                ProtocolMessages.BuildPush(StationEvents.PrintTask, stationId: StationId),
                StationEvents.DirCloudToStation));
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.ValidateDirection(stateMsg, StationEvents.DirCloudToStation)).Code);
        Assert.Equal(StationProtocolCodes.UnknownEvent,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.ValidateDirection(ProtocolMessages.BuildPush("future_event"))).Code);
    }

    [Fact]
    public void Commands_TtlExpiryAndClockSkew()
    {
        const double issued = 1764820000;
        Assert.Equal(issued + 15, ProtocolMessages.CommandExpiresAt(StationCommands.FlipConfirm, issued));
        Assert.Equal(5.0, ProtocolMessages.CommandTtl(StationCommands.QueryState));
        Assert.True(ProtocolMessages.IsQueueable(StationCommands.PickupDone));
        Assert.False(ProtocolMessages.IsQueueable(StationCommands.FlipConfirm));
        Assert.Equal(StationProtocolCodes.UnknownCommand,
            Assert.Throws<ProtocolException>(() => ProtocolMessages.IsQueueable("nope")).Code);
        Assert.Equal(StationProtocolCodes.UnknownCommand,
            Assert.Throws<ProtocolException>(() => ProtocolMessages.CommandTtl("nope")).Code);

        static JsonObject MakeCmd(string type = StationCommands.FlipConfirm, double? expiresAt = null) =>
            new()
            {
                ["cmd_id"] = StationIds.NewCommandId(),
                ["type"] = type,
                ["expires_at"] = expiresAt ?? issued + 15,
            };

        Assert.Equal(14.0, ProtocolMessages.ValidateCommand(MakeCmd(), now: issued + 1));
        Assert.Equal(-2.0, ProtocolMessages.ValidateCommand(
            MakeCmd(expiresAt: issued + 10), now: issued + 12));
        Assert.Equal(StationErrorCodes.Expired,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.ValidateCommand(MakeCmd(expiresAt: issued + 10), now: issued + 13.5)).Code);
        Assert.Equal(StationErrorCodes.ClockSkew,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.ValidateCommand(MakeCmd(expiresAt: issued + 20), now: issued + 1)).Code);
        Assert.Equal(StationProtocolCodes.UnknownCommand,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.ValidateCommand(new JsonObject
                {
                    ["cmd_id"] = StationIds.NewCommandId(),
                    ["type"] = "nope",
                    ["expires_at"] = issued,
                })).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.ValidateCommand(new JsonObject
                {
                    ["type"] = StationCommands.FlipConfirm,
                    ["expires_at"] = issued,
                })).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.ValidateCommand(new JsonObject
                {
                    ["cmd_id"] = StationIds.NewCommandId(),
                    ["type"] = StationCommands.FlipConfirm,
                })).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => ProtocolMessages.ValidateCommand(null)).Code);

        // type 的别名 t
        var alias = new JsonObject
        {
            ["cmd_id"] = StationIds.NewCommandId(),
            ["t"] = StationCommands.QueryState,
            ["expires_at"] = issued + 5,
        };
        Assert.Equal(5.0, ProtocolMessages.ValidateCommand(alias, now: issued));

        // 自定义容差
        Assert.Equal(StationErrorCodes.Expired,
            Assert.Throws<ProtocolException>(() =>
                ProtocolMessages.ValidateCommand(MakeCmd(expiresAt: issued), now: issued + 0.5, tolerance: 0.1)).Code);
    }

    // ------------------------------------------------------------------ 幂等缓存

    [Fact]
    public void IdempotencyCache_NewReplayConflictTrim()
    {
        var cache = new IdempotencyCache(maxEntries: 2);
        Assert.Equal(StationProtocol.ClaimNew, cache.Claim("k-a"));
        Assert.Equal(StationProtocol.ClaimReplay, cache.Claim("k-a"));
        var fp1 = StationIds.PayloadFingerprint(new JsonObject { ["x"] = 1 });
        Assert.Equal(StationProtocol.ClaimReplay, cache.Claim("k-a", fp1));
        Assert.Equal(StationProtocol.ClaimNew, cache.Claim("k-b", fp1));
        Assert.Equal(StationProtocol.ClaimReplay, cache.Claim("k-b", fp1));
        var fp2 = StationIds.PayloadFingerprint(new JsonObject { ["x"] = 2 });
        Assert.Equal(StationProtocol.ClaimConflict, cache.Claim("k-b", fp2));
        Assert.Equal(2, cache.Count);
        Assert.True(cache.Seen("k-a"));
        Assert.True(cache.Seen("k-b"));
        Assert.False(cache.Seen("missing"));

        Assert.Equal(StationProtocol.ClaimNew, cache.Claim("k-c"));
        Assert.Equal(2, cache.Count);
        Assert.False(cache.Seen("k-a"));
        Assert.True(cache.Seen("k-b"));
        Assert.True(cache.Seen("k-c"));

        var result = new JsonObject { ["duplicate"] = false };
        cache.StoreResult("k-c", result);
        var got = cache.GetResult("k-c") as JsonObject;
        Assert.NotNull(got);
        Assert.False(got!["duplicate"]!.GetValue<bool>());
        Assert.Null(cache.GetResult("k-b"));
        result["duplicate"] = true;
        Assert.False(((JsonObject)cache.GetResult("k-c")!)["duplicate"]!.GetValue<bool>());
        Assert.Throws<KeyNotFoundException>(() => cache.StoreResult("missing", 1));
        cache.Reset();
        Assert.Equal(0, cache.Count);
        Assert.False(cache.Seen("k-c"));
        Assert.Null(cache.GetResult("k-c"));

        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => cache.Claim("")).Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdempotencyCache(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdempotencyCache(-1));
    }

    // ------------------------------------------------------------------ 面板帧

    [Fact]
    public void PanelProtocol_FramesAndValidation()
    {
        var disp = StationPanel.Build(
            StationPanel.Disp,
            seq: 42,
            fields: new JsonObject
            {
                ["l1"] = "单号 HN20261204-0012",
                ["l2"] = "第1趟 12/25",
                ["l3"] = "请勿取纸",
                ["led"] = "blue",
                ["buzz"] = 0,
            });
        var frame = StationProtocolCodec.EncodeFrame(disp);
        Assert.EndsWith("\n", frame);
        Assert.Equal(1, frame.Count(c => c == '\n'));
        Assert.True(Encoding.UTF8.GetByteCount(frame) <= 512);
        Assert.Contains("请勿取纸", frame);
        var decoded = StationProtocolCodec.DecodeFrame(frame);
        Assert.Equal("单号 HN20261204-0012", decoded.Fields["l1"]!.GetValue<string>());
        Assert.Equal("第1趟 12/25", decoded.Fields["l2"]!.GetValue<string>());
        Assert.Equal(42, decoded.Seq);
        Assert.Equal(1, decoded.Version);
        Assert.Equal("blue", decoded.Fields["led"]!.GetValue<string>());
        Assert.Equal(0, decoded.Fields["buzz"]!.GetValue<int>());

        var sheetRaw = "{\"t\":\"sheet\",\"n\":12,\"ts\":1764820000}";
        var sheetDecoded = StationProtocolCodec.DecodeFrame(sheetRaw);
        Assert.Null(sheetDecoded.Seq);
        Assert.Equal(12, sheetDecoded.Fields["n"]!.GetValue<int>());
        var sheet = StationPanel.Build(StationPanel.Sheet, fields: new JsonObject { ["n"] = 12, ["ts"] = 1764820000 });
        Assert.Equal(StationPanel.PanelToHost, StationPanel.DirectionFor(sheet.Type));
        Assert.Equal(12, StationProtocolCodec.DecodeFrame(StationProtocolCodec.EncodeFrame(sheet)).Fields["n"]!.GetValue<int>());
        var btn = StationPanel.Build(StationPanel.Btn, fields: new JsonObject { ["id"] = "flip", ["ts"] = 1764820030 });
        Assert.Equal("flip", StationProtocolCodec.DecodeFrame(StationProtocolCodec.EncodeFrame(btn)).Fields["id"]!.GetValue<string>());

        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationPanel.Build(StationPanel.Ping)).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationPanel.Build(
                StationPanel.Disp, seq: 1, fields: new JsonObject { ["led"] = "purple" })).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationPanel.Build(
                StationPanel.Btn, fields: new JsonObject { ["id"] = "start" })).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationPanel.Build(
                StationPanel.Sheet, fields: new JsonObject { ["n"] = -1 })).Code);
        Assert.Equal(StationProtocolCodes.UnknownEvent,
            Assert.Throws<ProtocolException>(() => StationPanel.Build("future_panel", seq: 1)).Code);

        var oversized = new PanelMessage(StationPanel.Disp, 1, 1, new JsonObject { ["l1"] = new string('A', 600) });
        Assert.Equal(StationProtocolCodes.FrameTooLarge,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.EncodeFrame(oversized)).Code);
        Assert.Equal(StationProtocolCodes.FrameTooLarge,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeFrame("{\"v\":1,\"t\":\"disp\",\"l1\":\"" + new string('A', 600) + "\"}")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeFrame("{\"v\":1,\"t\":\"ping\"}\n{\"v\":1,\"t\":\"ping\"}\n")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.DecodeFrame("")).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.DecodeFrame("[1,2]")).Code);
        Assert.Equal(StationProtocolCodes.BadEncoding,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeFrame(new byte[] { (byte)'{', 0xFF, (byte)'}' })).Code);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => StationProtocolCodec.DecodeFrame("{\"v\":1,\"t\":1}")).Code);

        var unknownPanel = StationProtocolCodec.DecodeFrame("{\"v\":1,\"t\":\"future_panel\",\"x\":1}");
        Assert.Equal("future_panel", unknownPanel.Type);
        Assert.Equal(1, unknownPanel.Fields["x"]!.GetValue<int>());
        Assert.Equal(StationProtocolCodes.UnknownEvent,
            Assert.Throws<ProtocolException>(() =>
                StationProtocolCodec.DecodeFrame("{\"v\":1,\"t\":\"future_panel\"}", strict: true)).Code);

        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() =>
                StationPanel.Validate(disp, direction: StationPanel.PanelToHost)).Code);
        Assert.Throws<ArgumentException>(() =>
            StationPanel.Validate(disp, direction: "sideways"));
        Assert.Equal(new[] { "disp", "expect", "ping", "reset" }.OrderBy(x => x),
            StationPanel.HostTypes.OrderBy(x => x));
        Assert.Equal(6, StationPanel.PanelTypes.Count);
        Assert.Equal(5, StationPanel.Leds.Count);
        Assert.Equal(4, StationPanel.Buttons.Count);
    }
}

internal static class JsonNodeTestExtensions
{
    public static IReadOnlyList<KeyValuePair<string, JsonNode?>> DataAsObject(this JsonObject obj) =>
        ((JsonObject)obj["data"]!).ToList();
}

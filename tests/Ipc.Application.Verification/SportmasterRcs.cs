using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Integrations.SportmasterRcs;
using Ipc.Platform;

// All identifiers and replies below are synthetic protocol fixtures. The listener
// is a local peer, independent of the application database and its receipt journal.
static partial class SportmasterRcs
{
    static void Check(bool value, string message)
    { if (!value) throw new Exception("FAIL RCS20: " + message); Console.WriteLine("PASS RCS20: " + message); }
    static Exchange[] NonHeartbeatRequests(Peer peer) => peer.Requests.Where(post =>
    {
        using var json = JsonDocument.Parse(post.Body);
        var data = json.RootElement.GetProperty("data");
        return data.GetArrayLength() == 0 || data.EnumerateArray().Any(item => item.GetProperty("command").GetString() != "sorter.task.station_heartbeat");
    }).ToArray();
    static CapabilityBinding Binding(string endpoint) => new("integration", "sportmaster-rcs-task", "1.0.0", "sportmaster.integration", endpoint, "SPORTMASTER-RCS-SORTER-v1", new()
    {
        ["zone-id"] = "71",
        ["project-id"] = "83",
        ["heartbeat-interval-ms"] = "3600000",
        ["left-bcr-code"] = "TEST-LEFT-READER",
        ["right-bcr-code"] = "TEST-RIGHT-READER"
    });
    static FrozenRequest Request(CapabilityBinding binding, string position = "left", string barcode = "SYNTH-0001")
    {
        var reader = new DeviceBinding("parcel-reader", "manual", "synthetic.reader." + position, "1");
        var acquisition = new AcquisitionIdentity(reader.DeviceId, "synthetic-epoch", "synthetic-event", "synthetic-admission", DateTimeOffset.UtcNow);
        var payload = Wire.Encode(new ParcelPayload(barcode, "synthetic-admission", null, null, null, Acquisition: acquisition, PositionId: position, ReaderBinding: reader) { StationCode = "SYNTH-STATION" });
        return new(Wire.Id(), "sportmaster", Wire.Id(), "synthetic-admission", "wcs-slot", binding, Wire.Hash("synthetic-provider"), Wire.Hash("synthetic-configuration"), payload, Wire.Hash(payload), DateTimeOffset.UtcNow);
    }
    static string Response(string request, string mode, IReadOnlyDictionary<string, string>? vehicles = null)
    {
        using var j = JsonDocument.Parse(request); var id = j.RootElement.GetProperty("requestId").GetInt64();
        var heartbeat = j.RootElement.GetProperty("data").GetArrayLength() == 0 || j.RootElement.GetProperty("data")[0].GetProperty("command").GetString() == "sorter.task.station_heartbeat";
        if (heartbeat) return JsonSerializer.Serialize(new
        {
            requestId = id,
            result = j.RootElement.GetProperty("data").EnumerateArray().Reverse().Select(item => new
            {
                index = item.GetProperty("index").GetInt32(),
                success = true,
                command = "sorter.task.station_heartbeat",
                data = new
                {
                    stationCode = item.GetProperty("params").GetProperty("stationCode").GetString(),
                    bcrCode = item.GetProperty("params").GetProperty("bcrCode").GetString(),
                    agvNo = vehicles?.GetValueOrDefault(item.GetProperty("params").GetProperty("bcrCode").GetString()!) ?? "SYNTH-AGV-" + (item.GetProperty("params").GetProperty("bcrCode").GetString()!.Contains("RIGHT", StringComparison.OrdinalIgnoreCase) ? 2 : 1),
                    status = item.GetProperty("index").GetInt32() == 1 ? "IDLE" : "TASKING"
                }
            }).ToArray()
        });
        if (mode.StartsWith("no-destination", StringComparison.Ordinal))
        {
            var result = new Dictionary<string, object?> { ["index"] = 1, ["success"] = false, ["command"] = "sorter.task.dest_request", ["msg"] = "合成异常：未找到可用格口，请人工核对包裹。" };
            if (mode != "no-destination-without-data") result["data"] = new { chuteCode = mode == "no-destination-null" ? null : "" };
            return JsonSerializer.Serialize(new { requestId = id, result = new[] { result } });
        }
        if (mode == "malformed") return "{not-json";
        if (mode == "oversize") return new string('x', SportmasterRcsTaskService.MaximumResponseBytes + 500);
        var data = mode switch
        {
            "unpack" => "{\"barcode\":\"SYNTH-0001\",\"skuId\":\"SYNTH-SKU\",\"scanQty\":1,\"chutes\":[{\"chuteNo\":\"SYNTH-CHUTE\",\"orderNo\":\"SYNTH-ORDER\",\"remaining\":0,\"phase\":\"ASSIGNED\"}]}",
            "reject" => "null",
            _ => "{\"chuteCode\":\"SYNTH-CHUTE\",\"length\":null,\"width\":null,\"height\":null,\"weight\":null,\"taskId\":\"SYNTH-TASK\",\"skuId\":\"SYNTH-SKU\"}"
        };
        var code = mode == "unpack" ? "\"NEED_UNPACK\"" : mode == "reject" ? "\"SYNTH_OTHER_ERROR\"" : "null";
        var response = "{\"requestId\":" + (mode == "wrong-id" ? id + 1 : id) + ",\"result\":[{\"index\":" + (mode == "wrong-index" ? 2 : 1) + ",\"success\":" + (mode is "unpack" or "reject" ? "false" : "true") + ",\"code\":" + code + ",\"message\":" + code + ",\"args\":null,\"command\":\"" + (mode == "wrong-command" ? "synthetic.other" : "sorter.task.dest_request") + "\",\"data\":" + data + "}]}";
        return mode switch
        {
            "task-fields" => response.Replace("\"taskId\":", "\"waveNo\":\"0007-WAVE\",\"quantity\":\"0002\",\"taskId\":", StringComparison.Ordinal),
            "numeric-response-quantity" => response.Replace("\"taskId\":", "\"quantity\":2,\"taskId\":", StringComparison.Ordinal),
            "fractional-response-quantity" => response.Replace("\"taskId\":", "\"quantity\":1.5,\"taskId\":", StringComparison.Ordinal),
            "invalid-measurement" => response.Replace("\"length\":null", "\"length\":\"invalid\"", StringComparison.Ordinal),
            "numeric-wave" => response.Replace("\"taskId\":", "\"waveNo\":7,\"taskId\":", StringComparison.Ordinal),
            "duplicate" => response.Replace("\"requestId\":", "\"requestId\":0,\"requestId\":", StringComparison.Ordinal),
            "missing-chute" => response.Replace("\"chuteCode\":\"SYNTH-CHUTE\",", "", StringComparison.Ordinal),
            "blank-chute" => response.Replace("\"chuteCode\":\"SYNTH-CHUTE\"", "\"chuteCode\":\" \"", StringComparison.Ordinal),
            "measured" => response.Replace("\"length\":null,\"width\":null,\"height\":null,\"weight\":null", "\"length\":12.34,\"width\":5.6,\"height\":7,\"weight\":0.89", StringComparison.Ordinal).Replace("\"args\":null", "\"args\":{\"synthetic\":[1,\"alpha\"]}", StringComparison.Ordinal),
            _ => response
        };
    }
    public static async Task ProtocolChecks(string workspace)
    {
        await using var peer = new Peer(); var binding = Binding(peer.Endpoint);
        await using (var service = new SportmasterRcsTaskService(binding))
        {
            service.ConfigureRuntime(HeartbeatConfiguration(workspace, binding));
            await service.StartAsync(CancellationToken.None);
            Check((await service.HealthAsync(CancellationToken.None)).Ready && NonHeartbeatRequests(peer).Length == 0, "local lifecycle readiness creates no destination request");
            foreach (var mode in new[] { "assigned", "task-fields", "numeric-response-quantity", "fractional-response-quantity", "invalid-measurement", "numeric-wave", "unpack", "reject", "malformed", "wrong-id", "wrong-index", "wrong-command", "http-error", "redirect", "duplicate", "missing-chute", "blank-chute", "measured" })
            {
                peer.Mode = mode; var postCount = NonHeartbeatRequests(peer).Length; var original = Request(binding); var frozen = original with { IntegrationRequest = service.PrepareRequest(original, 7) };
                var reply = await service.RequestDestinationAsync(frozen, CancellationToken.None);
                if (mode == "assigned") await service.SendHeartbeatAsync(default);
                var actual = NonHeartbeatRequests(peer).Skip(postCount).Single();
                Check(actual.Bytes.SequenceEqual(Encoding.UTF8.GetBytes(frozen.IntegrationRequest.Body)) && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(actual.Bytes)) == frozen.IntegrationRequest.BodyHash && actual.Body == frozen.IntegrationRequest.Body && actual.Method == "POST" && actual.ContentType.StartsWith("application/json", StringComparison.Ordinal), mode + " sends exact pre-frozen JSON bytes once");
                using var body = JsonDocument.Parse(actual.Body); var envelope = body.RootElement; var item = envelope.GetProperty("data").EnumerateArray().Single(); var p = item.GetProperty("params");
                Check(envelope.GetProperty("source").GetString() == "BAR" && envelope.GetProperty("version").GetInt32() == 1 && envelope.GetProperty("locale").GetString() == "zh_CN" &&
                    envelope.GetProperty("requestId").GetInt64() == 7 && item.GetProperty("index").GetInt32() == 1 && item.GetProperty("command").GetString() == "sorter.task.dest_request" &&
                    p.GetProperty("zoneId").GetInt32() == 71 && p.GetProperty("projectId").GetInt32() == 83 && p.GetProperty("loadCode").GetString() == "SYNTH-0001" &&
                    p.GetProperty("stationCode").GetString() == "SYNTH-STATION" && p.GetProperty("bcrCode").GetString() == "TEST-LEFT-READER" && !p.GetProperty("specifiedChute").GetBoolean() &&
                    p.GetProperty("chuteCode").ValueKind == JsonValueKind.Null && p.GetProperty("quantity").GetInt32() == 1, mode + " preserves documented field casing, numbers, booleans, null and configured mapping");
                var bytes = Convert.FromBase64String(reply.HttpResponse!.BodyBase64);
                Check(bytes.SequenceEqual(Encoding.UTF8.GetBytes(actual.Response)) && reply.HttpResponse.BodyHash == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) && reply.HttpResponse.StatusCode == actual.StatusCode,
                    mode + " preserves original HTTP status and exact response bytes/hash");
                Check(reply.RequestId == frozen.Id && reply.PayloadHash == frozen.PayloadHash && reply.PhysicalCompleted != true, mode + " retains original local correlation without physical completion");
                switch (mode)
                {
                    case "task-fields":
                        Check(reply.BusinessAccepted == true && reply.Destination is { WaveNo: "0007-WAVE", Quantity: "0002" }, "optional response wave/quantity preserve strings including leading zeros independently of request quantity");
                        Check(Wire.Decode<StageReply>(Wire.Encode(reply)).Destination == reply.Destination, "new task fields survive persisted StageReply round trip");
                        break;
                    case "numeric-response-quantity":
                        Check(reply.BusinessAccepted == true && reply.Slot == "SYNTH-CHUTE" && reply.Destination?.Quantity == "2",
                            "numeric returned quantity is accepted and shown independently of request quantity");
                        break;
                    case "measured": Check(reply.BusinessAccepted == true && reply.Destination is { Length: 12.34m, Width: 5.6m, Height: 7m, Weight: 0.89m } && reply.Destination.ArgsJson == "{\"synthetic\":[1,\"alpha\"]}", "non-null args and positive measurements preserve exact values without inferred units/conversion"); break;
                    case "assigned":
                        Check(reply.BusinessAccepted == true && reply.Slot == "SYNTH-CHUTE" && reply.Destination is { Outcome: WcsDestinationOutcome.Assigned, TaskId: "SYNTH-TASK", SkuId: "SYNTH-SKU", Length: null, Width: null, Height: null, Weight: null, WaveNo: null, Quantity: null }, "older assigned reply preserves task/SKU and leaves added response fields absent");
                        var legacy = Wire.Encode(new { reply.Destination!.Outcome, reply.Destination.Code, reply.Destination.Message, reply.Destination.ArgsJson, reply.Destination.TaskId, reply.Destination.SkuId, reply.Destination.Length, reply.Destination.Width, reply.Destination.Height, reply.Destination.Weight, reply.Destination.Unpack });
                        Check(Wire.Encode(reply.Destination) == legacy && Wire.Encode(Wire.Decode<WcsDestinationResult>(legacy)) == legacy, "old destination bytes and identity hash are unchanged when new fields are absent");
                        break;
                    case "unpack": Check(reply.BusinessAccepted != true && reply.Destination is { Outcome: WcsDestinationOutcome.UnpackRequired, Code: "NEED_UNPACK", Unpack: { Barcode: "SYNTH-0001", SkuId: "SYNTH-SKU", ScanQty: 1 } } && reply.Destination.Unpack.Chutes.Single() == new WcsUnpackChute("SYNTH-CHUTE", "SYNTH-ORDER", 0, "ASSIGNED"), "NEED_UNPACK preserves all typed split-package details"); break;
                    case "reject": Check(reply.BusinessAccepted == false && reply.Destination is { Outcome: WcsDestinationOutcome.Rejected, Code: "SYNTH_OTHER_ERROR", Message: "SYNTH_OTHER_ERROR" }, "other explicit errors remain business rejections with original codes/messages"); break;
                    default: Check(reply.BusinessAccepted is null && reply.ProtocolAcknowledged != true && reply.Slot is null, mode + " remains unknown and cannot manufacture acceptance"); break;
                }
            }
            peer.Mode = "oversize";
            var oversized = Request(binding); oversized = oversized with { IntegrationRequest = service.PrepareRequest(oversized, 9) };
            var oversizedReply = await service.RequestDestinationAsync(oversized, CancellationToken.None);
            Check(oversizedReply.BusinessAccepted is null && oversizedReply.HttpResponse is { Complete: false } && Convert.FromBase64String(oversizedReply.HttpResponse.BodyBase64).Length == SportmasterRcsTaskService.MaximumResponseBytes + 1, "oversized response retains bounded prefix with Complete=false and unknown outcome");
            await PreparationGuards(service, binding, peer);
            var right = Request(binding, "right"); var rightWire = service.PrepareRequest(right, 8);
            Check(rightWire.RequestId != service.PrepareRequest(Request(binding), 7).RequestId && rightWire.Body.Contains("TEST-RIGHT-READER", StringComparison.Ordinal), "durable entity sequence allocates distinct numeric request IDs and right mapping");
            var before = NonHeartbeatRequests(peer).Length; Check(await service.QueryAsync(right, CancellationToken.None) is null && NonHeartbeatRequests(peer).Length == before, "unsupported original query never resubmits a destination request");
        }
        Console.WriteLine("PASS RCS20 COMPLETE: synthetic HTTP protocol, exact frozen wire custody and destination preparation guards");
    }
    static async Task PreparationGuards(SportmasterRcsTaskService service, CapabilityBinding binding, Peer peer)
    {
        var signedStyle = binding with { Implementation = "extension:sportmaster.rcs-task/sportmaster-rcs-task" };
        Check(service.GetRequestIdRange(signedStyle) is null && service.UsesAutomaticRequestIds, "SM preparation uses automatic persisted IDs without a configured range");
        var count = NonHeartbeatRequests(peer).Length; var original = Request(binding); var frozen = original with { IntegrationRequest = service.PrepareRequest(original, 11) };
        var alteredBody = frozen.IntegrationRequest!.Body + " ";
        try { await service.RequestDestinationAsync(frozen with { IntegrationRequest = frozen.IntegrationRequest with { Body = alteredBody, BodyHash = Wire.Hash(alteredBody) } }, CancellationToken.None); throw new Exception("Changed wire body accepted"); }
        catch (InvalidDataException) { Check(NonHeartbeatRequests(peer).Length == count, "tampered wire body fails before destination HTTP even when attacker recomputes its body hash"); }
        foreach (var sequence in new long[] { 0, -1 })
        {
            try { service.PrepareRequest(original, sequence); throw new Exception("Out-of-range sequence accepted"); }
            catch (InvalidDataException) { Check(NonHeartbeatRequests(peer).Length == count, "request-ID range rejects invalid durable sequence " + sequence + " without an external destination call"); }
        }
        try { service.PrepareRequest(Request(binding, "unknown"), 1); throw new Exception("Unknown position accepted"); }
        catch (InvalidDataException) { Check(NonHeartbeatRequests(peer).Length == count, "unknown position cannot guess a configured reader mapping"); }
        var invalid = new[]
        {
            binding with { Target = "http://127.0.0.1/synthetic-other-api" },
            binding with { Contract = "UNKNOWN-CONTRACT" },
            binding with { Parameters = new(binding.Parameters) { ["unexpected"] = "true" } },
            binding with { Parameters = new(binding.Parameters) { ["zone-id"] = "0" } },
            binding with { Parameters = new(binding.Parameters) { ["project-id"] = "invalid" } }
        };
        foreach (var value in invalid)
        {
            try { await using var rejected = new SportmasterRcsTaskService(value); throw new Exception("Invalid RCS binding accepted"); }
            catch (InvalidDataException) { Check(NonHeartbeatRequests(peer).Length == count, "invalid endpoint/contract/mapping configuration rejects before an external destination call"); }
        }
        var missingCameraCode = binding with { Parameters = new(binding.Parameters.Where(p => p.Key != "left-bcr-code")) };
        await using (var missingService = new SportmasterRcsTaskService(missingCameraCode))
        {
            try { missingService.PrepareRequest(Request(missingCameraCode), 1); throw new Exception("Missing camera code sent"); }
            catch (InvalidDataException) { Check(NonHeartbeatRequests(peer).Length == count, "missing active camera mapping refuses preparation before destination HTTP"); }
        }
        var specified = binding with { Parameters = new(binding.Parameters) { ["specified-chute"] = "true", ["chute-code"] = "SYNTH-EXPLICIT" } };
        await using var explicitService = new SportmasterRcsTaskService(specified); var explicitRequest = Request(specified);
        using var parsed = JsonDocument.Parse(explicitService.PrepareRequest(explicitRequest, 1).Body); var parameters = parsed.RootElement.GetProperty("data")[0].GetProperty("params");
        Check(!parameters.GetProperty("specifiedChute").GetBoolean() && parameters.GetProperty("chuteCode").ValueKind == JsonValueKind.Null, "retired fixed-chute settings cannot affect new ordinary destination requests");
    }
    static async Task<ParcelSnapshot> Wait(ParcelRuntime app, Func<ParcelSnapshot, bool> ready)
    {
        for (var i = 0; i < 200; i++) { var s = await app.SnapshotAsync(); if (ready(s)) return s; await Task.Delay(20); }
        throw new Exception("RCS application timeout: " + Wire.Encode(await app.SnapshotAsync()));
    }
    sealed class Factory(ParcelCapabilityFactory inner) : IParcelCapabilityFactory
    {
        static ParcelConfiguration Reference(ParcelConfiguration c)
        {
            var reference = c.Wcs! with { Implementation = "reference-integration", Version = "1.0.0", Target = "reference://integration/synthetic-rcs-verification", Contract = "PARCEL-REFERENCE-v1", Parameters = new() };
            return c with { Wcs = reference, CapabilityInstances = c.CapabilityInstances?.Select(x => x.InstanceId == c.Wcs.InstanceId ? reference : x).ToArray() };
        }
        public ParcelConfiguration Normalize(ParcelConfiguration c) => inner.Normalize(c);
        public void Validate(ParcelConfiguration c) { inner.Validate(inner.Normalize(Reference(c))); using var _ = new DisposableBindingCheck(c.Wcs!); }
        public CapabilityRequirements Requirements(CapabilityBinding b) => new(BusinessAcceptance: true, Query: false);
        public ParcelPorts Create(ParcelConfiguration c)
        {
            var p = inner.Create(inner.Normalize(Reference(c))); SportmasterRcsTaskService? service = null;
            try
            {
            service = new SportmasterRcsTaskService(c.Wcs!);
            service.ConfigureRuntime(c);
            var hashes = new Dictionary<string, string>(p.ImplementationHashes) { [c.Wcs!.InstanceId] = Wire.FileHash(typeof(SportmasterRcsTaskService).Assembly.Location) };
            // The unused reference integration never starts; dispose its owned resources.
            p.Wcs!.DisposeAsync().AsTask().GetAwaiter().GetResult(); return p with { Wcs = service, ImplementationHashes = hashes };
            }
            catch (Exception failure)
            {
                List<Exception> failures = [failure];
                var owned = new IAsyncDisposable?[] { service, p.Reader, p.Wcs, p.Plc, p.Weight, p.Login, p.Camera, p.Uploader }
                    .Concat(p.Readers?.Values.Cast<IAsyncDisposable>() ?? []).Concat(p.Devices?.Values.Cast<IAsyncDisposable>() ?? []).OfType<IAsyncDisposable>().Distinct();
                foreach (var port in owned) try { port.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception cleanup) { failures.Add(cleanup); }
                if (failures.Count > 1) throw new AggregateException("Fixture construction and cleanup failed", failures);
                throw;
            }
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
    sealed class DisposableBindingCheck(CapabilityBinding binding) : IDisposable
    {
        readonly SportmasterRcsTaskService service = new(binding);
        public void Dispose() => service.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    sealed record Exchange(string Method, string ContentType, string Body, int StatusCode, string Response)
    { public byte[] Bytes { get; init; } = []; }
    sealed class Peer : IAsyncDisposable
    {
        public readonly ConcurrentDictionary<string, string> Vehicles = new();
        readonly HttpListener listener = new(); readonly CancellationTokenSource stop = new(); readonly Task loop;
        readonly ConcurrentBag<Task> pending = [];
        public ConcurrentQueue<Exchange> Requests { get; } = new();
        readonly ConcurrentDictionary<long, string> cancelledRequests = new();
        public string CancelOriginal(long requestId)
        {
            var original = Requests.Single(exchange =>
            {
                using var body = JsonDocument.Parse(exchange.Body);
                return body.RootElement.GetProperty("requestId").GetInt64() == requestId &&
                    body.RootElement.GetProperty("data").EnumerateArray().Any(item => item.GetProperty("command").GetString() == RcsDestinationProtocol.Command);
            });
            var identity = Wire.Hash(original.Body); cancelledRequests.TryAdd(requestId, identity);
            return "SYNTHETIC customer peer cancelled exact original " + requestId + " body " + cancelledRequests[requestId];
        }
        public string Mode = "assigned";
        public Func<string, string>? ResponseTransform;
        public TaskCompletionSource? ResponseHold;
        public string Endpoint { get; }
        public Peer()
        {
            var reserve = new TcpListener(IPAddress.Loopback, 0); reserve.Start(); var port = ((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
            Endpoint = "http://127.0.0.1:" + port + "/rcs/sorter/api"; listener.Prefixes.Add("http://127.0.0.1:" + port + "/"); listener.Start(); SmRoundFixture.VehiclePeers[Endpoint] = (code, vehicle) => Vehicles[code] = vehicle; loop = Loop();
        }
        async Task Loop()
        {
            try { while (!stop.IsCancellationRequested) { var context = await listener.GetContextAsync().WaitAsync(stop.Token); pending.Add(Handle(context)); } }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (HttpListenerException) when (stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
        }
        async Task Handle(HttpListenerContext context)
        {
            try { await HandleCore(context); }
            catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
            catch (HttpListenerException) when (stop.IsCancellationRequested) { }
        }
        async Task HandleCore(HttpListenerContext context)
        {
            using var input = new MemoryStream(); await context.Request.InputStream.CopyToAsync(input, stop.Token);
            var bodyBytes = input.ToArray(); var body = new UTF8Encoding(false, true).GetString(bodyBytes); var mode = Mode;
            if (mode is "by-position" or "timeout-left")
            {
                using var json = JsonDocument.Parse(body); var data = json.RootElement.GetProperty("data");
                var leftDestination = data.GetArrayLength() == 1 && data[0].GetProperty("command").GetString() == RcsDestinationProtocol.Command &&
                    data[0].GetProperty("params").GetProperty("bcrCode").GetString() == "TEST-LEFT-READER";
                mode = leftDestination ? mode == "by-position" ? "unpack" : "timeout" : "assigned";
            }
            var response = Response(body, mode, Vehicles); response = ResponseTransform?.Invoke(response) ?? response;
            var status = mode == "http-error" ? 503 : mode == "redirect" ? 302 : 200;
            Requests.Enqueue(new(context.Request.HttpMethod, context.Request.ContentType ?? "", body, status, response) { Bytes = bodyBytes });
            var bodyCompleted = false;
            try
            {
                if (ResponseHold is { } hold) await hold.Task.WaitAsync(stop.Token);
                if (mode == "body-timeout")
                {
                    context.Response.SendChunked = true; context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"requestId\":"), stop.Token);
                    await context.Response.OutputStream.FlushAsync(stop.Token);
                    await Task.Delay(2500, stop.Token); return;
                }
                if (mode == "timeout") await Task.Delay(3500, stop.Token);
                // Deterministic deadline fixture: no success can race the client
                // timeout. Dispose owns cancellation and drains this handler.
                if (mode == "withhold-response") await Task.Delay(Timeout.Infinite, stop.Token);
                if (mode == "delayed-assignment") await Task.Delay(5500, stop.Token);
                var bytes = Encoding.UTF8.GetBytes(response); context.Response.StatusCode = status; if (mode == "redirect") context.Response.RedirectLocation = Endpoint + "/synthetic-followed"; context.Response.ContentType = "application/json"; context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes, stop.Token);
                bodyCompleted = true;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (HttpListenerException) { } // The timeout fixture intentionally closes the client.
            catch (IOException) { }
            finally
            {
                // An interrupted fixed-length response cannot be closed as a
                // complete message; abort it without hiding a handler failure.
                try { if (bodyCompleted) context.Response.Close(); else context.Response.Abort(); }
                catch (HttpListenerException) { } // A timed-out client may already have closed the connection.
                catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
            }
        }
        public async ValueTask DisposeAsync()
        { SmRoundFixture.VehiclePeers.TryRemove(Endpoint, out _); stop.Cancel(); listener.Close(); await loop; await Task.WhenAll(pending); stop.Dispose(); }
    }
}

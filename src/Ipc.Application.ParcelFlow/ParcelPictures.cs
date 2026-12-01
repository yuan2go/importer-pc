using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime
{
    CameraInspectionStore? parcelPictures;
    // At most one current, unadmitted camera frame per position. These are
    // session evidence, not jobs or an archive, and are never restored at startup.
    readonly Dictionary<string, CameraOriginalImage> blockedInputPictures = [];
    string? parcelPictureFailure;
    DateTimeOffset nextParcelPictureRetention;
    void InitializeParcelPictures()
    {
        if (!definition.UsesArrivalRounds) return;
        // Main's business OriginalFrame archive is the only producer for daily
        // pictures. Open an existing 03 cache only for legacy read/retention.
        if (!Directory.Exists(Path.Combine(directory!, "parcel-pictures"))) return;
        try
        {
            parcelPictures = new(directory!, () => Effective.Retention?.MinimumFreeBytes ?? SystemParameterDefaults.MinimumFreeBytes,
                automatic: true, retentionDays: () => Effective.Retention?.HistoryDays ?? SystemParameterDefaults.HistoryDays);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { parcelPictureFailure = "日常包裹留图不可用，原件保留：" + error.GetType().Name; }
    }
    void MaintainParcelPictures()
    {
        if (parcelPictures is not { } pictures || DateTimeOffset.UtcNow < nextParcelPictureRetention) return;
        nextParcelPictureRetention = DateTimeOffset.UtcNow.AddMinutes(1);
        pictures.ScheduleParcelRetention(Effective.Retention?.HistoryDays ?? SystemParameterDefaults.HistoryDays);
    }
    public async Task<ParcelPictureResult> ReadParcelPictureAsync(ParcelPictureQuery query, CancellationToken token)
    {
        try
        {
            var result = await ReadParcelPictureCoreAsync(query, token).ConfigureAwait(false);
            WriteRuntimeLog("原图留档", "包裹图片读取结果", new { query.OperationId, query.ObservationId, result.Status,
                result.Detail, ImageObservationId = result.Image?.Metadata.ObservationId, SourceEventId = result.Image?.Metadata.SourceEventId });
            return result;
        }
        catch (Exception error)
        {
            WriteRuntimeLog("原图留档", "包裹图片读取失败", new { query.OperationId, query.ObservationId, Error = error.ToString() }, "警告");
            throw;
        }
    }
    Task<ParcelPictureResult> ReadParcelPictureCoreAsync(ParcelPictureQuery query, CancellationToken token) => OwnedRead(async owned =>
    {
        if (query.RoundId is { } roundId)
        {
            if (query.OperationId is not null || query.ObservationId is not null || !Guid.TryParseExact(roundId, "N", out _))
                throw new ArgumentException("必须提供准确的单一轮次身份。");
            SmParcelRound? round; string? roundOperatorSession;
            await gate.WaitAsync(owned).ConfigureAwait(false);
            try
            {
                if (!definition.UsesArrivalRounds || !SessionValid || stopped) throw new InvalidOperationException("当前轮次图片读取不可用。");
                round = repository!.Round(roundId);
                roundOperatorSession = currentOperator?.SessionId;
            }
            finally { gate.Release(); }
            if (round?.OriginalFrame is not { State: "Saved" } original)
                return new ParcelPictureResult("Missing", "本轮没有成功保存的原图，不能使用其他轮次图片。", null, null, null);
            if (original.RelativeFile != "images/original-frames/round." + roundId + ".png" ||
                original.Length is <= 0 or > 67108864 || !ProductValidation.IsSafeRelativeFile(directory!, original.RelativeFile, out var file)) throw new InvalidDataException("Round image identity differs");
            RecoveryFiles.RequireOrdinaryAncestors(file);
            var png = await File.ReadAllBytesAsync(file, owned).ConfigureAwait(false);
            if (png.Length != original.Length || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)) != original.FileSha256)
                throw new InvalidDataException("Round image original hash differs");
            await gate.WaitAsync(owned).ConfigureAwait(false);
            try
            {
                owned.ThrowIfCancellationRequested();
                if (stopped || !SessionValid || currentOperator?.SessionId != roundOperatorSession)
                    throw new InvalidOperationException("操作员会话已变化，请重新读取本轮图片。");
            }
            finally { gate.Release(); }
            return new ParcelPictureResult("Available", "本轮保存的完整原图。", null, null, null)
            { Archived = new(null, original, png) { RoundId = roundId } };
        }
        if ((query.OperationId is null) == (query.ObservationId is null) || query.OperationId?.Length > 256 || query.ObservationId?.Length > 256)
            throw new ArgumentException("必须提供一个准确原作业或当前观察身份，不能按条码猜配图像。");
        AcquisitionIdentity? acquisition = null; string? observationId = query.ObservationId; string? operationId = query.OperationId;
        string? operatorSession; string? expectedObservationHash = null; bool manual;
        CameraDebugRequestEvidence? debugPicture = null;
        OriginalFrameArchive? archived = null;
        await gate.WaitAsync(owned).ConfigureAwait(false);
        try
        {
            if (!definition.UsesArrivalRounds || !SessionValid || stopped) throw new InvalidOperationException("当前操作员会话或作业读取不可用。");
            operatorSession = currentOperator?.SessionId;
            if (operationId is not null)
            {
                var op = operations.GetValueOrDefault(operationId) ?? repository!.ReadOperation(operationId);
                if (op is null) return new ParcelPictureResult("Missing", "原作业不存在或已按保留策略清理；不能以同码的其他作业补图。", operationId, null, null);
                acquisition = op.Acquisition; expectedObservationHash = op.ObservationId; manual = op.OperatorInput is not null;
                if (op.DebugRequest is { } debug) { Management.Require(); debugPicture = debug; }
                archived = op.OriginalFrame;
                if (archived is not null && (archived.Acquisition != op.Acquisition || archived.RelativeFile != "images/original-frames/" + op.Id + ".png"))
                    throw new InvalidDataException("原业务留图身份/路径与原作业不符。");
            }
            else
            {
                // Diagnostic blocked input is not a current parcel, but its exact
                // owned image remains queryable without projecting it onto a card.
                var input = positions.Keys.Select(p => DisplayedInput(p)).OfType<ParcelInputSnapshot>()
                    .Concat(blockedInputs.Values).Where(i => i.Observation.Id == observationId)
                    .DistinctBy(i => new AcquisitionIdentity(i.Observation.DeviceId, i.Observation.Epoch,
                        i.Observation.SourceEventId, i.Observation.AdmissionId, i.Observation.ObservedAt)).SingleOrDefault();
                if (input is null) return new ParcelPictureResult("Missing", "当前观察已变化，请从原作业记录打开对应图片。", null, observationId, null);
                var o = input.Observation; manual = o.OperatorInput is not null;
                var round = CurrentRound(input.PositionId);
                if (round is not null && smRoundPictures.TryGetValue(round.Id, out var roundPicture) && roundPicture.Metadata.ObservationId == observationId)
                    return new ParcelPictureResult("Available", "本轮对应的原始图片。", null, observationId, CopyInputPicture(roundPicture));
                if (!manual && blockedInputPictures.TryGetValue(input.PositionId, out var blockedImage) &&
                    blockedImage.Metadata.ObservationId == observationId &&
                    ContinuingBlockedObservation(input.PositionId, o) is not null)
                    return new ParcelPictureResult("Available", "本次未受理条码对应的完整原图，尚未请求格口。", null, observationId,
                        CopyInputPicture(blockedImage));
                if (o.InspectionSessionId is not null) return new ParcelPictureResult("Isolated", "本次是隔离调试输入；请在获授权的调试会话查看原始证据。", null, observationId, null);
                acquisition = manual ? null : o.Acquisition;
                operationId = input.OperationId;
                if (operationId is not null)
                {
                    var op = operations.GetValueOrDefault(operationId) ?? repository!.ReadOperation(operationId);
                    archived = op?.OriginalFrame;
                    if (archived is not null && (archived.Acquisition != acquisition || archived.RelativeFile != "images/original-frames/" + operationId + ".png"))
                        throw new InvalidDataException("本次观察与原业务留图身份不符。");
                }
            }
        }
        finally { gate.Release(); }
        if (debugPicture is { } originalDebug)
        {
            var authority = Management.Require();
            using var protectedRead = CancellationTokenSource.CreateLinkedTokenSource(owned, authority);
            var original = await Task.Run(() => InspectionStore.Image(originalDebug.FrameId), protectedRead.Token).ConfigureAwait(false);
            protectedRead.Token.ThrowIfCancellationRequested(); Management.Require();
            if (original is not null && (original.Metadata.DeviceId != originalDebug.DeviceId || original.Metadata.Epoch != originalDebug.Epoch ||
                original.Metadata.SourceEventId != originalDebug.SourceEventId || original.Metadata.OriginalSha256 != originalDebug.OriginalSha256 ||
                original.Metadata.SessionId != originalDebug.SessionId)) throw new InvalidDataException("调试原图与原请求证据不一致，拒绝显示。");
            return new(original is null ? "Missing" : "Available", original is null ? "调试原图未保留或已清理；原测试请求和回执仍保留。" : "原调试请求对应原帧；受当前管理授权保护。", operationId, original?.Metadata.ObservationId, original);
        }
        if (archived is not null && operationId is not null)
        {
            if (archived.State != "Saved") return new(archived.State, "原图留档状态：" + archived.State + "；" + (archived.Failure ?? "正在等待原帧后台保存，不重新拍照。"), operationId, observationId, null);
            var file = archived;
            var png = await Task.Run(() =>
            {
                if (file.Width <= 0 || file.Height <= 0 || (long)file.Width * file.Height > 33554432 || file.Length is not > 0 or > 41943040 ||
                    !ExtensionSchema.IsHash(file.FileSha256 ?? "") || !ExtensionSchema.IsHash(file.RawSha256 ?? "") ||
                    !ProductValidation.IsSafeRelativeFile(directory!, file.RelativeFile, out var path)) throw new InvalidDataException("原图留档格式/大小/哈希或路径无效。");
                RecoveryFiles.RequireOrdinaryAncestors(path);
                if (new FileInfo(path).Length != file.Length) throw new InvalidDataException("原图长度不符，保留原件。");
                var bytes = File.ReadAllBytes(path);
                if (bytes.LongLength != file.Length || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) != file.FileSha256)
                    throw new InvalidDataException("原图文件完整性不符，拒绝展示。");
                return bytes;
            }, owned).ConfigureAwait(false);
            await gate.WaitAsync(owned).ConfigureAwait(false);
            try { if (!SessionValid || currentOperator?.SessionId != operatorSession || stopped) throw new InvalidOperationException("操作员会话已改变，图片未返回。"); }
            finally { gate.Release(); }
            return new ParcelPictureResult("Available", "原业务同帧PNG留档，文件身份与哈希已核对。", operationId, observationId, null)
            { Archived = new(operationId, file, png) };
        }
        if (manual) return new("NoAcquisition", "此条码来自键盘或PDA键盘输入，没有同帧相机采集证据，不使用实时图或其他包裹图片补配。", operationId, observationId, null);
        if (acquisition is null) return new("Missing", "原记录未包含可核对的相机采集身份，无法取得对应原图。", operationId, observationId, null);
        var identity = acquisition;
        var result = await Task.Run(() =>
        {
            if (parcelPictures is not { } store) return new ParcelPictureResult("Unavailable", parcelPictureFailure ?? "日常留图尚未可用。", operationId, observationId, null);
            var frame = observationId is null ? store.FindAcquisition(identity) : store.Find(observationId);
            if (frame is null) return new ParcelPictureResult("Missing", store.Fault ?? "对应原图尚未持久化、未留存或已按配额/保留期清理，可稍后刷新；业务记录仍保留。", operationId, observationId, null);
            if (frame.DeviceId != identity.DeviceId || frame.Epoch != identity.Epoch || frame.SourceEventId != identity.SourceEventId ||
                frame.CapturedAt != identity.ObservedAt || frame.IsolatedSessionId is not null ||
                expectedObservationHash is not null && Wire.Hash(frame.DeviceId + ":" + frame.Epoch + ":" + frame.SourceEventId) != expectedObservationHash)
                throw new InvalidDataException("原图与原包裹采集身份不一致，拒绝展示。");
            if (!frame.ImageAvailable) return new ParcelPictureResult("Evicted", frame.ImageState, operationId, frame.ObservationId, null);
            var image = store.Image(frame.Id);
            return new ParcelPictureResult(image is null ? "Evicted" : "Available", image is null ? "读取期间原图已按配额轮替，请保留原业务记录。" : "原包裹同帧图像，原始像素完整性已核对。",
                operationId, frame.ObservationId, image);
        }, owned).ConfigureAwait(false);
        await gate.WaitAsync(owned).ConfigureAwait(false);
        try { if (!SessionValid || currentOperator?.SessionId != operatorSession || stopped) throw new InvalidOperationException("操作员会话已改变，图片未返回。"); }
        finally { gate.Release(); }
        owned.ThrowIfCancellationRequested(); return result;
    }, token);

    static CameraOriginalImage CopyInputPicture(CameraOriginalImage image) => image with
    {
        Gray8 = image.Gray8.ToArray(),
        Metadata = image.Metadata with { Symbols = image.Metadata.Symbols.Select(s => s with { Corners = s.Corners.ToArray() }).ToArray() }
    };
}

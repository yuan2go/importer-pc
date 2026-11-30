using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.ParcelFlow.Desktop;

public partial class ParcelViewModel
{
    (Guid Owner, long Revision, ParcelConfiguration Candidate)? unconfirmedSubmission;
    bool submittingConfiguration;
    bool savingEditedConfiguration;
    string submissionEditorSignature = "", submissionEditorDocument = "";

    public async Task SaveEditedConfigurationAsync()
    {
        if (savingEditedConfiguration) return;
        SetConfigurationCheckSummary(null);
        configurationSubmissionOutcome = configurationSubmissionDetail = "";
        ParameterEditor?.ClearIssues();
        savingEditedConfiguration = true;
        NotifyConfigurationReview();
        try
        {
            if (HasUnsavedDisplayPreferences && smPreferences?.Validate() is { } preferenceError)
            {
                Message = preferenceError;
                return;
            }
            if (HasUnsavedConfiguration)
            {
                await RequireManagementModeAsync();
                if (CanEditFormConfiguration)
                {
                    try { await SaveCapabilitiesAsync(); }
                    catch (Exception error) when (error is InvalidOperationException or System.IO.InvalidDataException or ArgumentException)
                    {
                        ParameterEditor?.ReportBackendFailure("", error.Message);
                        Message = ChineseInterfaceText.ParameterMessage(error.Message, UiText.Get("Param.FixHighlighted"));
                    }
                }
                else await SaveAdvancedConfigurationAsync();
            }
            if (!HasUnconfirmedConfigurationSubmission && !HasUnsavedConfiguration && HasUnsavedDisplayPreferences)
                await SaveWindowPreferenceAsync();
        }
        finally
        {
            savingEditedConfiguration = false;
            NotifyConfigurationReview();
        }
    }

    async Task<ConfigurationSubmissionResult> SubmitConfigurationAsync(long expected, ParcelConfiguration candidate)
    {
        if (submittingConfiguration || unconfirmedSubmission is not null)
            throw new InvalidOperationException(UiText.Get("Settings.RecoverSave"));
        var capturedSignature = ConfigurationEditSignature();
        var capturedDocument = configurationAuthority == "高级JSON" ? ConfigurationDraft : Ipc.Platform.Wire.Encode(candidate);
        var capturedReason = string.IsNullOrWhiteSpace(ConfigurationReason) ? AutomaticReason(candidate) : ConfigurationReason;
        submittingConfiguration = true;
        configurationSubmissionOutcome = configurationSubmissionDetail = "";
        NotifyConfigurationReview();
        try
        {
            var validation = await ServiceAsync(() => application.ValidateConfigurationAsync(candidate));
            if (validation.Status != "Validated")
            {
                configurationSubmissionOutcome = "Rejected";
                configurationSubmissionDetail = ChineseInterfaceText.ParameterMessage(validation.Reason, "请修正标出的设置后再保存。");
                NotifyConfigurationReview(); validationState = configurationSubmissionDetail; ParameterEditor?.ReportBackendFailure("", validation.Reason);
                Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary)); Message = validationState; return new("Rejected", validation.Reason, expected, "");
            }
            var owner = draftRuntimeId ?? throw new InvalidOperationException("先读取原运行实例");
            submissionEditorSignature = capturedSignature; submissionEditorDocument = capturedDocument;
            unconfirmedSubmission = (owner, expected, candidate); NotifyConfigurationReview(); validationState = "正在保存设置"; Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary));
            BusinessReceipt? receipt = null;
            try { receipt = await ServiceAsync(() => application.StageConfigurationAsync(expected, candidate, capturedReason)); }
            catch (Exception error)
            {
                // A failed call can have committed before returning its receipt.
                System.Diagnostics.Trace.TraceWarning("Configuration write receipt unavailable: {0}", error.GetType().Name);
            }
            return await InspectSubmissionAsync(receipt);
        }
        finally { submittingConfiguration = false; NotifyConfigurationReview(); }
    }

    string AutomaticReason(ParcelConfiguration candidate)
    {
        var baseline = configurationReviewBaseline ?? structuredBase;
        var names = baseline is null ? [] : BuildConfigurationChangeItems(baseline, candidate)
            .Select(change => change.Label).Where(label => label.Length > 0).Distinct().ToArray();
        if (names.Length == 0) return "设置页保存";
        var reason = "设置页修改：" + string.Join("、", names.Take(6)) + (names.Length > 6 ? " 等 " + names.Length + " 项" : "");
        return reason.Length <= 1024 ? reason : reason[..1024];
    }

    async Task<ConfigurationSubmissionResult> InspectSubmissionAsync(BusinessReceipt? receipt = null)
    {
        var submitted = unconfirmedSubmission ?? throw new InvalidOperationException("没有需要确认的保存记录");
        ConfigurationSubmissionResult result = new("Unknown", "", submitted.Revision, "");
        var transportFailures = 0;
        for (var attempt = 0; attempt < 3 && result.Status == "Unknown"; attempt++)
        {
            if (attempt > 0) await Task.Delay(400 * attempt);
            try { result = await ServiceAsync(() => application.InspectConfigurationSubmissionAsync(submitted.Owner, submitted.Revision, submitted.Candidate)); }
            catch (Exception error)
            {
                transportFailures++;
                System.Diagnostics.Trace.TraceWarning("Configuration readback attempt {0}: {1}", attempt + 1, error.GetType().Name);
            }
        }
        configurationSubmissionOutcome = result.Status;
        configurationSubmissionDetail = result.Status switch
        {
            "Effective" when receipt?.Status == "Effective" => ChineseInterfaceText.ParameterMessage(receipt.Reason, "设置已保存并生效。"),
            "Effective" => "设置已保存并生效。设备连接状态请查看作业页，详细原因可在运维工具的“设备调试”中核对。",
            "PendingRestart" when receipt?.Status == "PendingRestart" => ChineseInterfaceText.ParameterMessage(receipt.Reason, "更改已保存，重启软件后生效。"),
            "PendingRestart" => "更改已保存。请查看待生效设置的当前状态。",
            "Unchanged" => "设置与当前一致。",
            "Unknown" when transportFailures == 3 => UiText.Get("Settings.SaveServiceUnavailable"),
            "Unknown" => UiText.Get("Settings.RecoverSave"),
            "Conflict" => UiText.Get("Settings.SaveRevisionChanged"),
            "NotSaved" when receipt?.Status == "Rejected" => ChineseInterfaceText.ParameterMessage(receipt.Reason, "本次未保存，请检查当前设置和操作条件后重试。"),
            "NotSaved" => "本次未保存。原设置保留，可以重试。",
            _ => "请检查当前设置后重试。"
        };
        if (result.Status != "Unknown") unconfirmedSubmission = null;
        if (result.Status is "PendingRestart" or "Unchanged" or "Effective")
        {
            ConfigurationReason = "";
            savedEditorSignature = submissionEditorSignature; savedCandidate = submissionEditorDocument; configurationReviewBaseline = submitted.Candidate; reviewedConfigurationSignature = null;
            Changed(nameof(HasUnsavedConfiguration));
            draftConfigurationRevision = result.Revision; Changed(nameof(DraftRevisionState));
            // The new draft hash comes from the same Application authority, never a UI file read.
            if (application is IParcelConfigurationDraftApplication access)
                try { editorConfigurationHash = await ServiceAsync(() => access.ConfigurationEditorHashAsync(result.Revision)); }
                catch (Exception) { editorConfigurationHash = null; }
        }
        validationState = configurationSubmissionDetail;
        NotifyConfigurationReview(); Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary)); Message = validationState; return result;
    }
    public async Task InspectLastSaveAsync()
    {
        if (unconfirmedSubmission is not null && !submittingConfiguration) _ = await InspectSubmissionAsync();
    }
}

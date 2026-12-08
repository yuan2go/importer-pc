using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

internal sealed class LaneBarcodeInputController(Func<string, bool> matchesActiveContainer)
{
    internal sealed record InputBasis(Guid Runtime, long Configuration, string? Observation, string? Operation,
        string? Round, string? Arrival, string? Placement);

    internal const int MaximumLength = 4096;
    const int PdaMinimumLength = 6, PdaRapidGapMs = 35, PdaMaximumGapMs = 250, PdaEnterGapMs = 100;
    (int At, int Length, char Character)? expectedKeyboardText;
    int? lastKeyboardCharacterAt;
    int rapidCharacterGaps;
    bool completedInputBurst;
    string? terminalObservationKey;

    internal InputBasis? Basis { get; private set; }
    internal SubmitParcelBarcode? PendingRequest { get; private set; }
    internal bool IsSubmitting { get; private set; }
    internal bool IsEditing { get; private set; }
    internal bool Overflow { get; private set; }
    internal bool RetainsTerminalText { get; private set; }
    internal bool InputLocked => IsSubmitting || PendingRequest is not null;

    internal static bool AcceptsInsertion(int textLength, int selectionLength, string? text) =>
        text is not null && text.Length <= MaximumLength - (textLength - selectionLength) && !text.Any(char.IsControl);

    internal void RejectInsertion() => Overflow = true;

    internal bool PrepareResultReplacement()
    {
        if (InputLocked) return false;
        if (completedInputBurst)
        {
            completedInputBurst = false;
            IsEditing = false;
            Basis = null;
            ResetPdaDetection();
        }
        return !IsEditing;
    }

    internal bool RetainDisplayedText(string? observationKey, bool positionAvailable = true)
    {
        if (positionAvailable && terminalObservationKey == observationKey) return true;
        RetainsTerminalText = false;
        return false;
    }

    internal void ExpectKeyboardText(string text, int? timestamp, int length, int selectionStart, int selectionLength)
    {
        // A keyboard wedge only counts when its message actually inserts a key
        // into the complete result replacement or appends at the end.
        expectedKeyboardText = timestamp is not { } at || text.Length != 1 ? null :
            selectionLength == length ? (at, 1, text[0]) :
            selectionLength == 0 && selectionStart == length ? (at, length + 1, text[0]) : null;
    }

    internal void ChangeText(string text, InputBasis? currentBasis)
    {
        if (InputLocked) return;
        if (expectedKeyboardText is { } key && text.Length == key.Length && text[^1] == key.Character)
        {
            expectedKeyboardText = null;
            if (text.Length == 1) { lastKeyboardCharacterAt = key.At; rapidCharacterGaps = 0; }
            else if (lastKeyboardCharacterAt is { } previous && WithinInputGap(key.At, previous, PdaMaximumGapMs))
            {
                if (WithinInputGap(key.At, previous, PdaRapidGapMs)) rapidCharacterGaps++;
                lastKeyboardCharacterAt = key.At;
            }
            else ResetPdaDetection();
        }
        else ResetPdaDetection();

        RetainsTerminalText = false;
        IsEditing = text.Length > 0;
        if (IsEditing) CaptureBasis(currentBasis);
        else { Basis = null; Overflow = false; }
    }

    internal void CaptureBasis(InputBasis? basis) => Basis ??= basis;

    internal bool MatchesPlacement(string? arrival, string? placement) =>
        Basis?.Arrival == arrival && Basis?.Placement == placement;

    internal bool PlacementChanged(string? arrival, string? placement)
    {
        if (Basis is null || MatchesPlacement(arrival, placement)) return false;
        ResetPdaDetection();
        return IsEditing && PendingRequest is null;
    }

    internal void Rebase(string text, InputBasis? currentBasis)
    {
        ResetPdaDetection();
        RetainsTerminalText = false;
        IsEditing = text.Length > 0;
        if (currentBasis is not null) Basis = currentBasis;
    }

    internal void ClearDraft()
    {
        ResetPdaDetection();
        RetainsTerminalText = false;
        IsEditing = false;
        Overflow = false;
        Basis = null;
    }

    internal bool RejectActiveContainer(string text, string? observationKey)
    {
        if (InputLocked || !IsEditing || Overflow || !matchesActiveContainer(text)) return false;
        KeepCompletedText(observationKey);
        return true;
    }

    internal ParcelBarcodeInputKind Classify(int textLength, int? enterTimestamp) =>
        enterTimestamp is { } entered && lastKeyboardCharacterAt is { } last && textLength >= PdaMinimumLength &&
        rapidCharacterGaps >= textLength / 2 && WithinInputGap(entered, last, PdaEnterGapMs)
            ? ParcelBarcodeInputKind.PdaKeyboard : ParcelBarcodeInputKind.Keyboard;

    internal SubmitParcelBarcode BeginSubmission(string position, string text, int? enterTimestamp)
    {
        if (PendingRequest is null)
        {
            var basis = Basis ?? throw new InvalidOperationException("Missing barcode input basis");
            PendingRequest = new(Wire.Id(), basis.Runtime, basis.Configuration, position, text,
                Classify(text.Length, enterTimestamp), basis.Observation, basis.Operation)
            {
                ExpectedRoundId = basis.Round,
                ExpectedArrivalGeneration = basis.Arrival,
                ExpectedPlacementBoundary = basis.Placement
            };
            ResetPdaDetection();
        }
        IsSubmitting = true;
        return PendingRequest;
    }

    internal void CompleteSubmission(string? observationKey)
    {
        PendingRequest = null;
        IsEditing = false;
        Basis = null;
        KeepCompletedText(observationKey);
    }

    internal void FinishSubmission() => IsSubmitting = false;

    void KeepCompletedText(string? observationKey)
    {
        completedInputBurst = true;
        RetainsTerminalText = true;
        terminalObservationKey = observationKey;
    }

    internal void ResetPdaDetection()
    {
        expectedKeyboardText = null;
        lastKeyboardCharacterAt = null;
        rapidCharacterGaps = 0;
    }

    static bool WithinInputGap(int later, int earlier, uint maximumMs) => unchecked((uint)(later - earlier)) <= maximumMs;
}

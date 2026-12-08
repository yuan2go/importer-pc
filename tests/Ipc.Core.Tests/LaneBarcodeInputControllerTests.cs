using Ipc.Application.Contracts;
using Ipc.Application.Sportmaster.Desktop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class LaneBarcodeInputControllerTests
{
    static LaneBarcodeInputController.InputBasis Basis(string arrival = "vehicle-1", string placement = "placement-1") =>
        new(Guid.NewGuid(), 6, "read-1", "operation-1", "round-1", arrival, placement);

    [TestMethod]
    [DataRow(20, 50, ParcelBarcodeInputKind.PdaKeyboard)]
    [DataRow(90, 50, ParcelBarcodeInputKind.Keyboard)]
    [DataRow(20, 101, ParcelBarcodeInputKind.Keyboard)]
    [DataRow(251, 50, ParcelBarcodeInputKind.Keyboard)]
    public void NativeMessageTimingDistinguishesScannerAndKeyboard(int characterGap, int enterGap, ParcelBarcodeInputKind expected)
    {
        var input = new LaneBarcodeInputController(_ => false);
        const string text = "123456";
        const int start = int.MaxValue - 10;
        for (var index = 0; index < text.Length; index++)
        {
            input.ExpectKeyboardText(text[index].ToString(), unchecked(start + index * characterGap), index, index, 0);
            input.ChangeText(text[..(index + 1)], null);
        }

        var entered = unchecked(start + (text.Length - 1) * characterGap + enterGap);
        Assert.AreEqual(expected, input.Classify(text.Length, entered));
    }

    [TestMethod]
    public void PlacementChangeFreezesDraftUntilRebased()
    {
        var input = new LaneBarcodeInputController(_ => false);
        var initial = Basis();
        var next = initial with { Arrival = "vehicle-2", Placement = "placement-2", Round = "round-2" };
        input.ChangeText("123", initial);
        Assert.IsFalse(input.PlacementChanged(initial.Arrival, initial.Placement));
        Assert.IsTrue(input.PlacementChanged(next.Arrival, next.Placement));
        input.ChangeText("123456", next);
        Assert.AreEqual(initial, input.Basis);
        Assert.IsFalse(input.MatchesPlacement(next.Arrival, next.Placement));
        Assert.IsFalse(input.PrepareResultReplacement());

        input.Rebase("123456", next);
        Assert.AreEqual(next, input.Basis);
        Assert.IsTrue(input.MatchesPlacement(next.Arrival, next.Placement));
        var request = input.BeginSubmission("left", "123456", null);
        Assert.AreEqual("vehicle-2", request.ExpectedArrivalGeneration);
        Assert.AreEqual("placement-2", request.ExpectedPlacementBoundary);
        Assert.AreEqual("round-2", request.ExpectedRoundId);
    }

    [TestMethod]
    public void PasteValidatesInsertableLengthAndRejectsControlCharacters()
    {
        Assert.IsTrue(LaneBarcodeInputController.AcceptsInsertion(4096, 1, "9"));
        Assert.IsFalse(LaneBarcodeInputController.AcceptsInsertion(4096, 1, "99"));
        Assert.IsFalse(LaneBarcodeInputController.AcceptsInsertion(0, 0, "123\t456"));
        Assert.IsFalse(LaneBarcodeInputController.AcceptsInsertion(0, 0, "123\n456"));
        Assert.IsFalse(LaneBarcodeInputController.AcceptsInsertion(0, 0, null));

        var input = new LaneBarcodeInputController(_ => false);
        input.ChangeText("draft", Basis());
        input.RejectInsertion();
        Assert.IsTrue(input.Overflow);
        input.ChangeText("", null);
        Assert.IsFalse(input.Overflow);
        Assert.IsNull(input.Basis);
    }

    [TestMethod]
    public void FirstKeyReplacesDisplayedResultWhileEditsKeepSelection()
    {
        var input = new LaneBarcodeInputController(_ => false);
        Assert.IsTrue(input.PrepareResultReplacement());
        input.ChangeText("456", Basis());
        Assert.IsFalse(input.PrepareResultReplacement());
        input.BeginSubmission("right", "456", null);
        input.CompleteSubmission("shown-observation");
        Assert.IsFalse(input.PrepareResultReplacement());
        input.FinishSubmission();

        Assert.IsTrue(input.RetainDisplayedText("shown-observation"));
        Assert.IsTrue(input.PrepareResultReplacement());
        input.ExpectKeyboardText("7", 50, 3, 0, 3);
        input.ChangeText("7", Basis());
        Assert.IsFalse(input.PrepareResultReplacement());
        Assert.IsFalse(input.RetainsTerminalText);
    }

    [TestMethod]
    public void ActiveContainerRejectsOnlyTheMatchingInputAndKeepsItSelectedForReplacement()
    {
        var input = new LaneBarcodeInputController(code => string.Equals(code.Trim(), "BOX-1", StringComparison.OrdinalIgnoreCase));
        var basis = Basis();
        input.ChangeText("box-2", basis);
        Assert.IsFalse(input.RejectActiveContainer("box-2", "read"));
        input.ChangeText(" box-1 ", basis);
        Assert.IsTrue(input.RejectActiveContainer(" box-1 ", "read"));
        Assert.IsNull(input.PendingRequest);
        Assert.IsTrue(input.PrepareResultReplacement());
        Assert.IsNull(input.Basis);
        Assert.IsTrue(input.RetainDisplayedText("read"));
    }

    [TestMethod]
    public void LostReceiptReusesTheOriginalCommandAndBlocksReplacement()
    {
        var input = new LaneBarcodeInputController(_ => false);
        input.ChangeText("original", Basis());
        var first = input.BeginSubmission("left", "original", null);
        input.FinishSubmission();
        Assert.IsTrue(input.InputLocked);
        Assert.IsFalse(input.PrepareResultReplacement());
        input.ChangeText("replacement", Basis("different vehicle"));
        var retry = input.BeginSubmission("left", "replacement", null);
        Assert.AreSame(first, retry);
        Assert.AreEqual("original", retry.Barcode);
    }
}

using System.Text;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Input;
using WowUI.Core;

namespace VelaShell.Terminal.Tests.Input;

/// <summary>
/// <see cref="TerminalKeyRouter" /> 的决策树回归。
/// </summary>
[TestClass]
[TestCategory("KeyRouter")]
public class TerminalKeyRouterTests
{
    private readonly TerminalModes _modes = new();

    private TerminalKeyAction Classify(
        TerminalKey key,
        KeyModifiers modifiers,
        bool canScrollHistory = false,
        bool ctrlCCopiesSelection = false) =>
        TerminalKeyRouter.Classify(key, modifiers, _modes, TerminalType.XtermColor256, canScrollHistory, ctrlCCopiesSelection);

    [TestMethod]
    public void ImeProcessed_IsPassedThrough_NeverEncoded()
    {
        TerminalKeyAction action = Classify(TerminalKey.ImeProcessed, KeyModifiers.None);
        Assert.AreEqual(TerminalKeyActionKind.ImePassthrough, action.Kind);
    }

    [TestMethod]
    public void CtrlShiftC_CopiesSelection() =>
        Assert.AreEqual(TerminalKeyActionKind.CopySelection, Classify(TerminalKey.C, KeyModifiers.Control | KeyModifiers.Shift).Kind);

    [TestMethod]
    public void CtrlShiftV_Pastes() =>
        Assert.AreEqual(TerminalKeyActionKind.PasteClipboard, Classify(TerminalKey.V, KeyModifiers.Control | KeyModifiers.Shift).Kind);

    [TestMethod]
    public void ShiftInsert_Pastes_InsteadOfEncodingCsi2Tilde() =>
        Assert.AreEqual(TerminalKeyActionKind.PasteClipboard, Classify(TerminalKey.Insert, KeyModifiers.Shift).Kind);

    [TestMethod]
    public void PageUp_OnMainScreenWithScrollback_ScrollsHistoryUp()
    {
        TerminalKeyAction action = Classify(TerminalKey.PageUp, KeyModifiers.None, canScrollHistory: true);
        Assert.AreEqual(TerminalKeyActionKind.ScrollHistory, action.Kind);
        Assert.AreEqual(1, action.ScrollPageDirection);
    }

    [TestMethod]
    public void PageDown_WithShift_ScrollsEvenWithoutScrollback()
    {
        TerminalKeyAction action = Classify(TerminalKey.PageDown, KeyModifiers.Shift, canScrollHistory: false);
        Assert.AreEqual(TerminalKeyActionKind.ScrollHistory, action.Kind);
        Assert.AreEqual(-1, action.ScrollPageDirection);
    }

    [TestMethod]
    public void PageUp_OnAltScreen_IsEncodedForTheFullScreenApp()
    {
        TerminalKeyAction action = Classify(TerminalKey.PageUp, KeyModifiers.None, canScrollHistory: false);
        Assert.AreEqual(TerminalKeyActionKind.SendBytes, action.Kind);
        Assert.AreSequenceEqual("\x1b[5~"u8.ToArray(), action.Bytes);
    }

    [TestMethod]
    public void ShiftHome_StripsShift_SoReadlineSeesPlainHome()
    {
        TerminalKeyAction plain = Classify(TerminalKey.Home, KeyModifiers.None);
        TerminalKeyAction shifted = Classify(TerminalKey.Home, KeyModifiers.Shift);
        Assert.AreEqual(TerminalKeyActionKind.SendBytes, shifted.Kind);
        Assert.AreSequenceEqual(plain.Bytes, shifted.Bytes);
    }

    [TestMethod]
    public void CtrlC_WithSelectionAndSettingOn_Copies_InsteadOfInterrupting() =>
        Assert.AreEqual(
            TerminalKeyActionKind.CopySelection,
            Classify(TerminalKey.C, KeyModifiers.Control, ctrlCCopiesSelection: true).Kind);

    [TestMethod]
    public void CtrlC_WithoutSelection_SendsInterrupt()
    {
        TerminalKeyAction action = Classify(TerminalKey.C, KeyModifiers.Control, ctrlCCopiesSelection: false);
        Assert.AreEqual(TerminalKeyActionKind.SendBytes, action.Kind);
        Assert.AreSequenceEqual(new byte[] { 0x03 }, action.Bytes);
    }

    [TestMethod]
    public void PlainCharacterKey_ProducesNoAction_TextArrivesViaTextInput() =>
        Assert.AreEqual(TerminalKeyActionKind.None, Classify(TerminalKey.A, KeyModifiers.None).Kind);

    [TestMethod]
    public void Backspace_EncodesDelete()
    {
        TerminalKeyAction action = Classify(TerminalKey.Back, KeyModifiers.None);
        Assert.AreEqual(TerminalKeyActionKind.SendBytes, action.Kind);
        Assert.AreSequenceEqual(new byte[] { 0x7F }, action.Bytes);
    }

    [TestMethod]
    public void CtrlBackspace_SendsEscDelete_SoReadlineKillsAWord()
    {
        TerminalKeyAction action = Classify(TerminalKey.Back, KeyModifiers.Control);
        Assert.AreEqual(TerminalKeyActionKind.SendBytes, action.Kind);
        Assert.AreSequenceEqual(new byte[] { 0x1B, 0x7F }, action.Bytes);
    }

    [TestMethod]
    public void AltBackspace_SendsTheSameKillWordSequence() =>
        Assert.AreSequenceEqual(
            Classify(TerminalKey.Back, KeyModifiers.Control).Bytes,
            Classify(TerminalKey.Back, KeyModifiers.Alt).Bytes);

    [TestMethod]
    public void Enter_EncodesCarriageReturn()
    {
        TerminalKeyAction action = Classify(TerminalKey.Enter, KeyModifiers.None);
        Assert.AreEqual(TerminalKeyActionKind.SendBytes, action.Kind);
        Assert.AreSequenceEqual(Encoding.ASCII.GetBytes("\r"), action.Bytes);
    }
}

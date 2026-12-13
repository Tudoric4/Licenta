using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Feedback;
using Licenta.Core.Inspection;
using Licenta.Core.Logging;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>
/// The feedback part of the Inspection page (docs/feedback.md, "Paginile"): for a recorded result,
/// the user says whether it is really OK or NOK; NOK opens a quick Brush with the predicted map
/// already drawn. Feedback can be given while an inspection runs and after it stopped, on any
/// result of the list, and taken back ("Undo") after a confirmation; the database decides whether
/// it still can be.
/// </summary>
public sealed partial class InspectionViewModel
{
    /// <summary>The brush size the quick Brush starts with, as in the Dataset page.</summary>
    internal const int DefaultBrushRadius = 8;

    private InspectionProject? _runProject;
    private IReadOnlyList<InspectionDefectType> _runDefectTypes = [];
    private InspectionResultItemViewModel? _feedbackTarget;
    private InspectionResultItemViewModel? _brushItem;
    private bool _isSendingFeedback;

    /// <summary>The active defect types the quick Brush can paint, by class index.</summary>
    public ObservableCollection<InspectionDefectType> BrushTypes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BrushClassIndex), nameof(CanBrushPaint))]
    public partial InspectionDefectType? BrushType { get; set; }

    /// <summary>The value the brush paints: the class index of <see cref="BrushType"/>, 0 when there is none.</summary>
    public byte BrushClassIndex => BrushType is { ClassIndex: > 0 and <= byte.MaxValue } type ? (byte)type.ClassIndex : (byte)0;

    [ObservableProperty]
    public partial int BrushRadius { get; set; } = DefaultBrushRadius;

    [ObservableProperty]
    public partial bool IsBrushEraser { get; set; }

    /// <summary>True while the quick Brush of a NOK answer is open in place of the picture.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBrushPaint), nameof(BrushHint))]
    [NotifyCanExecuteChangedFor(nameof(FeedbackOkCommand), nameof(FeedbackNokCommand), nameof(FeedbackSaveCommand), nameof(FeedbackCancelCommand), nameof(FeedbackUndoCommand))]
    public partial bool IsBrushOpen { get; private set; }

    /// <summary>The picture the quick Brush draws on, as PNG.</summary>
    [ObservableProperty]
    public partial byte[]? BrushImage { get; private set; }

    /// <summary>The mask being drawn; it starts as the map the model predicted.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBrushPaint))]
    public partial MaskDocument? BrushMask { get; private set; }

    public bool CanBrushPaint => IsBrushOpen && BrushMask is not null && BrushType is not null && !_isSendingFeedback;

    /// <summary>Why the brush cannot paint, when the project has no active defect type.</summary>
    public string BrushHint => IsBrushOpen && BrushTypes.Count == 0 ? Localizer[TextKeys.InspectionBrushNoTypes] : string.Empty;

    /// <summary>True when the result the feedback is about is a recorded inspection: the feedback card is shown.</summary>
    public bool ShowFeedback => _feedbackTarget is { CanTakeFeedback: true };

    /// <summary>True while OK and NOK can be answered for that result (not answered yet in this window).</summary>
    public bool CanGiveFeedback => _feedbackTarget is { CanTakeFeedback: true, HasFeedback: false };

    /// <summary>
    /// True while the feedback of that result can be asked back: the result is marked as confirmed,
    /// in this window or earlier, and the database named that feedback. Whose feedback it is, and
    /// whether it can still be taken back, is the database's decision.
    /// </summary>
    public bool CanUndoFeedback => _feedbackTarget is { CanTakeFeedback: true, HasFeedback: true, FeedbackId: > 0 };

    /// <summary>
    /// The name of the result the feedback is about (during a camera run, the chosen row, not the
    /// live picture). While the quick Brush is open it stays the result being marked, whatever
    /// row is chosen meanwhile: Save sends that one.
    /// </summary>
    public string FeedbackTargetTitle => (_brushItem ?? _feedbackTarget)?.Title ?? string.Empty;

    public string FeedbackTargetDetail => (_brushItem ?? _feedbackTarget)?.DetailText ?? string.Empty;

    /// <summary>What was confirmed for that result; empty while nothing was.</summary>
    public string FeedbackStateText => _feedbackTarget is { CanTakeFeedback: true } item ? item.FeedbackText ?? string.Empty : string.Empty;

    /// <summary>The last re-training check this page asked for; for tests.</summary>
    internal Task RetrainingCheck { get; private set; } = Task.CompletedTask;

    /// <summary>The result is right as it is: the product is OK. Sent at once.</summary>
    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public async Task FeedbackOkAsync()
    {
        if (!CanAnswer() || _feedbackTarget is not { } item)
        {
            return;
        }

        ClearMessages();
        await SendFeedbackAsync(item, FeedbackLabel.Ok, null);
    }

    /// <summary>The product has a defect: opens the quick Brush with the predicted map, to be corrected and saved.</summary>
    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public async Task FeedbackNokAsync()
    {
        if (!CanAnswer() || _feedbackTarget is not { } item)
        {
            return;
        }

        ClearMessages();
        SetSending(true);
        try
        {
            var picture = item.Result.WorkPng;
            var predicted = item.Result.MaskPng;
            if (picture is null && item.Result.ImageKey != Guid.Empty)
            {
                // The list keeps the pictures of the newest results only; the others are read again.
                picture = await _service.ReadImageAsync(item.StorageKey, item.Result.ImageKey, ScopeToken);
                predicted = item.Result.DefectPixels > 0 ? await _service.ReadMaskAsync(item.StorageKey, item.Result.ImageKey, ScopeToken) : null;
            }

            if (picture is null)
            {
                ErrorMessage = Localizer[TextKeys.InspectionFeedbackErrorImage];
                return;
            }

            // The session of a run that is still on knows the newest Champion's types.
            var types = (_session?.DefectTypes ?? _runDefectTypes).Where(t => t.IsActive && t.ClassIndex is > 0 and <= byte.MaxValue).OrderBy(t => t.ClassIndex).ToList();
            var allowed = new bool[byte.MaxValue + 1];
            foreach (var type in types)
            {
                allowed[type.ClassIndex] = true;
            }

            // Decoding is image processing: never on the UI thread.
            var pixels = await Task.Run(() => PredictedPixels(predicted, allowed), ScopeToken);

            BrushTypes.Clear();
            foreach (var type in types)
            {
                BrushTypes.Add(type);
            }

            BrushType = types.FirstOrDefault(t => t.ClassIndex == item.Result.DefectClassIndex) ?? types.FirstOrDefault();
            IsBrushEraser = false;
            _brushItem = item;
            NotifyFeedbackTarget();
            BrushImage = picture;
            BrushMask = new MaskDocument(pixels);
            IsBrushOpen = true;
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
        finally
        {
            SetSending(false);
        }
    }

    /// <summary>Sends NOK with the mask drawn (without a mask when nothing is marked).</summary>
    [RelayCommand(CanExecute = nameof(CanSaveBrush))]
    public async Task FeedbackSaveAsync()
    {
        if (!CanSaveBrush() || _brushItem is not { } item || BrushMask is not { } mask)
        {
            return;
        }

        ClearMessages();
        if (await SendFeedbackAsync(item, FeedbackLabel.Defect, mask.Pixels.ToArray()))
        {
            CloseBrush();
        }
    }

    /// <summary>Closes the quick Brush; nothing is sent.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelBrush))]
    public void FeedbackCancel() => CloseBrush();

    /// <summary>
    /// Takes back the feedback of the result the card names, after a confirmation. The result is
    /// the one named when the user pressed, whatever the list does while the question is open,
    /// and the feedback is the one the card was showing then: the call carries its id, so it can
    /// never take back a feedback somebody gave on the same result since.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    public async Task FeedbackUndoAsync()
    {
        if (!CanUndo() || _feedbackTarget is not { FeedbackId: > 0 and var feedbackId } item)
        {
            return;
        }

        ClearMessages();

        // Nothing else is answered or sent while the question is open or the call is on its way.
        SetSending(true);
        try
        {
            var confirmed = await _dialogs.ConfirmAsync(
                Localizer[TextKeys.InspectionFeedbackUndoTitle],
                Localizer.Format(TextKeys.InspectionFeedbackUndoMessage, item.Title),
                Localizer[TextKeys.InspectionFeedbackUndoConfirm],
                Localizer[TextKeys.CommonCancel],
                ScopeToken);
            if (!confirmed || !item.HasFeedback || item.FeedbackId != feedbackId)
            {
                return;
            }

            var result = await _feedback.UndoAsync(item.Result, feedbackId, ScopeToken);
            await ShowUndoResultAsync(item, result);
        }
        catch (DataAccessException ex)
        {
            // Whether the feedback was taken back is not known: the mark stays, with the id of
            // that feedback. A second attempt names the same feedback: if the first one went
            // through, the database answers the same success again (and the files of the
            // removed picture are deleted then); it writes nothing, and it cannot reach a
            // feedback given on this result in the meantime.
            Logger.UiDatabaseError(nameof(FeedbackUndoAsync), ex);
            ErrorMessage = Localizer[TextKeys.ErrorDatabase];
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
        finally
        {
            SetSending(false);
        }
    }

    private bool CanAnswer() => CanGiveFeedback && !_isSendingFeedback && !IsBrushOpen;

    private bool CanUndo() => CanUndoFeedback && !_isSendingFeedback && !IsBrushOpen;

    private bool CanSaveBrush() => IsBrushOpen && !_isSendingFeedback && _brushItem is { HasFeedback: false };

    private bool CanCancelBrush() => IsBrushOpen && !_isSendingFeedback;

    /// <summary>
    /// The predicted map as mask values, keeping only the active defect types (the database
    /// accepts no other value). An unreadable map is an empty mask. Runs on a background thread.
    /// </summary>
    private static byte[] PredictedPixels(byte[]? png, bool[] allowed)
    {
        if (png is null || !MaskCodec.TryDecode(png, byte.MaxValue, out var pixels))
        {
            return new byte[MaskDocument.Size * MaskDocument.Size];
        }

        for (var i = 0; i < pixels.Length; i++)
        {
            if (!allowed[pixels[i]])
            {
                pixels[i] = 0;
            }
        }

        return pixels;
    }

    /// <summary>The mask as PNG, or null when nothing is marked ("not marked"). Runs on a background thread.</summary>
    private static byte[]? EncodeMask(byte[] pixels) => pixels.AsSpan().ContainsAnyExcept((byte)0) ? MaskCodec.Encode(pixels) : null;

    /// <summary>Sends the feedback and shows how it ended. True when the inspection now has a feedback.</summary>
    private async Task<bool> SendFeedbackAsync(InspectionResultItemViewModel item, FeedbackLabel label, byte[]? maskPixels)
    {
        if (_runProject is not { } project)
        {
            return false;
        }

        SetSending(true);
        try
        {
            var png = maskPixels is null ? null : await Task.Run(() => EncodeMask(maskPixels), ScopeToken);
            var result = await _feedback.SubmitAsync(project, item.Result, label, png, ScopeToken);
            return await ShowFeedbackResultAsync(item, label, result);
        }
        catch (DataAccessException ex)
        {
            Logger.UiDatabaseError(nameof(SendFeedbackAsync), ex);
            ErrorMessage = Localizer[TextKeys.ErrorDatabase];
            return false;
        }
        catch (StorageException ex)
        {
            Logger.DatasetStorageFailed(nameof(SendFeedbackAsync), ex);
            ErrorMessage = Localizer[TextKeys.DatasetErrorStorage];
            return false;
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
            return false;
        }
        finally
        {
            SetSending(false);
        }
    }

    private async Task<bool> ShowFeedbackResultAsync(InspectionResultItemViewModel item, FeedbackLabel label, FeedbackResult result)
    {
        switch (result.Status)
        {
            case FeedbackStatus.Done:
                item.MarkFeedback(label, result.FeedbackId);
                InfoMessage = result.Outcome switch
                {
                    FeedbackOutcome.SameContent => Localizer[TextKeys.InspectionFeedbackSameContent],
                    FeedbackOutcome.NearTestImage => Localizer[TextKeys.InspectionFeedbackNearTest],
                    _ => result.RetrainThreshold is { } threshold && threshold > 0 && result.PendingCount is { } pending
                        ? Localizer.Format(TextKeys.InspectionFeedbackSavedQueue, pending, threshold)
                        : Localizer[TextKeys.InspectionFeedbackSaved],
                };
                NotifyFeedbackTarget();
                if (result.RetrainingDue)
                {
                    StartRetrainingCheck();
                }

                return true;
            case FeedbackStatus.AlreadyGiven:
                // The feedback the inspection already has, named by the database: Undo asks for that one.
                item.MarkFeedback(null, result.FeedbackId);
                InfoMessage = Localizer[TextKeys.InspectionFeedbackAlreadyGiven];
                NotifyFeedbackTarget();
                return true;
            case FeedbackStatus.NotAuthorized:
                await ShowCommonFailureAsync(DatasetStatus.NotAuthorized, ScopeToken);
                return false;
            case FeedbackStatus.ProjectUnavailable:
                await ShowCommonFailureAsync(DatasetStatus.NotFound, ScopeToken);
                return false;
            case FeedbackStatus.StorageFailed:
                await ShowCommonFailureAsync(DatasetStatus.StorageFailed, ScopeToken);
                return false;
            case FeedbackStatus.NotFound:
                ErrorMessage = Localizer[TextKeys.InspectionFeedbackErrorNotFound];
                return false;
            case FeedbackStatus.InvalidInput:
                ErrorMessage = Localizer[TextKeys.InspectionFeedbackErrorInvalid];
                return false;
            case FeedbackStatus.DatasetFull:
                ErrorMessage = Localizer.Format(TextKeys.InspectionFeedbackErrorDatasetFull, TrainingRules.MaxImages);
                return false;
            case FeedbackStatus.ImageUnavailable:
                ErrorMessage = Localizer[TextKeys.InspectionFeedbackErrorImage];
                return false;
            default:
                Logger.UiUnexpectedStatus(nameof(SendFeedbackAsync), result.Status.ToString());
                ErrorMessage = Localizer[TextKeys.ErrorGeneric];
                return false;
        }
    }

    private async Task ShowUndoResultAsync(InspectionResultItemViewModel item, FeedbackUndoResult result)
    {
        switch (result.Status)
        {
            case FeedbackUndoStatus.Done:
                item.ClearFeedback();
                InfoMessage = !result.PictureRemoved
                    ? Localizer[TextKeys.InspectionFeedbackUndone]
                    : result.RetrainThreshold is { } threshold && threshold > 0 && result.PendingCount is { } pending
                        ? Localizer.Format(TextKeys.InspectionFeedbackUndoneQueue, pending, threshold)
                        : Localizer[TextKeys.InspectionFeedbackUndonePicture];
                NotifyFeedbackTarget();
                return;
            case FeedbackUndoStatus.NoFeedback:
                // The feedback the card showed is gone (taken back from elsewhere): the mark goes.
                // If the result has another feedback by now, the next answer says so.
                item.ClearFeedback();
                InfoMessage = Localizer[TextKeys.InspectionFeedbackUndoneNothing];
                NotifyFeedbackTarget();
                return;
            case FeedbackUndoStatus.NotOwner:
                ErrorMessage = Localizer[TextKeys.InspectionFeedbackUndoErrorNotOwner];
                return;
            case FeedbackUndoStatus.AlreadyUsed:
                ErrorMessage = Localizer[TextKeys.InspectionFeedbackUndoErrorUsed];
                return;
            case FeedbackUndoStatus.TrainingRunning:
                ErrorMessage = Localizer[TextKeys.InspectionFeedbackUndoErrorRunning];
                return;
            case FeedbackUndoStatus.NotAuthorized:
                await ShowCommonFailureAsync(DatasetStatus.NotAuthorized, ScopeToken);
                return;
            case FeedbackUndoStatus.ProjectUnavailable:
                await ShowCommonFailureAsync(DatasetStatus.NotFound, ScopeToken);
                return;
            default:
                Logger.UiUnexpectedStatus(nameof(FeedbackUndoAsync), result.Status.ToString());
                ErrorMessage = Localizer[TextKeys.ErrorGeneric];
                return;
        }
    }

    private void CloseBrush()
    {
        _brushItem = null;
        IsBrushOpen = false;
        BrushMask = null;
        BrushImage = null;
        BrushTypes.Clear();
        BrushType = null;
        NotifyFeedbackTarget();
    }

    private void SetSending(bool value)
    {
        _isSendingFeedback = value;
        OnPropertyChanged(nameof(CanBrushPaint));
        NotifyFeedbackCommands();
    }

    private void NotifyFeedbackCommands()
    {
        FeedbackOkCommand.NotifyCanExecuteChanged();
        FeedbackNokCommand.NotifyCanExecuteChanged();
        FeedbackSaveCommand.NotifyCanExecuteChanged();
        FeedbackCancelCommand.NotifyCanExecuteChanged();
        FeedbackUndoCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// The result the feedback is about: the chosen row of the list, when there is one. While a
    /// run is on, only a chosen row: what is shown then changes with every picture (or is the
    /// live camera picture, which is not recorded), and an answer must never land on a result
    /// other than the one the card named when the user pressed. With no row chosen and nothing
    /// running, the result shown.
    /// </summary>
    private InspectionResultItemViewModel? FindFeedbackTarget()
    {
        if (IsRunning || SelectedResult is not null)
        {
            return SelectedResult;
        }

        if (CurrentResult is { } shown)
        {
            foreach (var item in Results)
            {
                if (ReferenceEquals(item.Result, shown))
                {
                    return item;
                }
            }
        }

        return SelectedResult;
    }

    /// <summary>Called when the result shown, the selection or the list changed. Cheap when nothing changed (a camera frame).</summary>
    private void UpdateFeedbackTarget()
    {
        var target = FindFeedbackTarget();
        if (!ReferenceEquals(target, _feedbackTarget))
        {
            _feedbackTarget = target;
            NotifyFeedbackTarget();
        }
    }

    private void NotifyFeedbackTarget()
    {
        OnPropertyChanged(nameof(ShowFeedback));
        OnPropertyChanged(nameof(CanGiveFeedback));
        OnPropertyChanged(nameof(CanUndoFeedback));
        OnPropertyChanged(nameof(FeedbackTargetTitle));
        OnPropertyChanged(nameof(FeedbackTargetDetail));
        OnPropertyChanged(nameof(FeedbackStateText));
        NotifyFeedbackCommands();
    }

    /// <summary>Asks whether a due re-training may start now. Fire and forget: the trigger never throws.</summary>
    private void StartRetrainingCheck() => RetrainingCheck = CheckRetrainingAsync();

    private async Task CheckRetrainingAsync()
    {
        try
        {
            await _retrainingTrigger.CheckAsync(ScopeToken);
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
    }

    partial void OnCurrentResultChanged(InspectionResult? value) => UpdateFeedbackTarget();

    partial void OnIsRunningChanged(bool value) => UpdateFeedbackTarget();

    partial void OnBrushRadiusChanged(int value)
    {
        var allowed = Math.Clamp(value, MaskDocument.MinRadius, MaskDocument.MaxRadius);
        if (allowed != value)
        {
            BrushRadius = allowed;
        }
    }
}

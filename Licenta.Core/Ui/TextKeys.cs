using Licenta.Core.Auth;
using Licenta.Core.Ml;

namespace Licenta.Core.Ui;

/// <summary>
/// Keys of the interface texts used from C#. Every constant must exist in
/// <c>Licenta/Resources/Strings.resx</c> and <c>Strings.ro.resx</c>; a test checks it. Keys used
/// only from XAML (<c>{loc:Loc Key}</c>) are not listed here; another test checks those.
/// </summary>
public static class TextKeys
{
    public const string AppTitle = "App_Title";

    public const string ErrorGeneric = "Error_Generic";
    public const string ErrorDatabase = "Error_Database";
    public const string ErrorConfig = "Error_Config";
    public const string ErrorAlreadyRunning = "Error_AlreadyRunning";
    public const string ErrorSchemaMismatch = "Error_SchemaMismatch";
    public const string ErrorSessionEnded = "Error_SessionEnded";
    public const string ErrorNotAuthorized = "Error_NotAuthorized";

    public const string CommonOk = "Common_Ok";
    public const string CommonCancel = "Common_Cancel";
    public const string CommonNever = "Common_Never";
    public const string CommonSentences = "Common_Sentences";

    public const string ValidationEmptyFields = "Validation_EmptyFields";
    public const string ValidationPasswordsDoNotMatch = "Validation_PasswordsDoNotMatch";
    public const string ValidationInvalidUsername = "Validation_InvalidUsername";
    public const string ValidationInvalidPassword = "Validation_InvalidPassword";

    public const string ThrottledMinutes = "Throttled_Minutes";
    public const string ThrottledSeconds = "Throttled_Seconds";
    public const string ThrottledGeneric = "Throttled_Generic";

    public const string LoginEmptyFields = "Login_EmptyFields";
    public const string LoginInvalidCredentials = "Login_InvalidCredentials";
    public const string LoginNoticeSessionEnded = "Login_Notice_SessionEnded";
    public const string LoginNoticeAdministratorCreated = "Login_Notice_AdministratorCreated";
    public const string LoginNoticeAlreadyInitialized = "Login_Notice_AlreadyInitialized";

    public const string RoleAdmin = "Role_Admin";
    public const string RoleOperator = "Role_Operator";

    public const string NavDashboard = "Nav_Dashboard";
    public const string NavProjects = "Nav_Projects";
    public const string NavDataset = "Nav_Dataset";
    public const string NavTraining = "Nav_Training";
    public const string NavInspection = "Nav_Inspection";
    public const string NavHistory = "Nav_History";
    public const string NavUsers = "Nav_Users";
    public const string NavSettings = "Nav_Settings";

    public const string LockExplanation = "Lock_Explanation";
    public const string LockEmptyPassword = "Lock_EmptyPassword";
    public const string LockInvalidPassword = "Lock_InvalidPassword";
    public const string LockSessionEnded = "Lock_SessionEnded";

    public const string DashboardWelcome = "Dashboard_Welcome";
    public const string DashboardMlIdleInfo = "Dashboard_Ml_IdleInfo";
    public const string DashboardMlVramValue = "Dashboard_Ml_VramValue";
    public const string DashboardMlNoGpu = "Dashboard_Ml_NoGpu";
    public const string DashboardMlTorchOk = "Dashboard_Ml_TorchOk";
    public const string DashboardMlTorchCpuOnly = "Dashboard_Ml_TorchCpuOnly";
    public const string DashboardMlTorchGpuFailed = "Dashboard_Ml_TorchGpuFailed";
    public const string DashboardMlTorchMissing = "Dashboard_Ml_TorchMissing";
    public const string DashboardMlLastChecked = "Dashboard_Ml_LastChecked";
    public const string DashboardMlNotChecked = "Dashboard_Ml_NotChecked";
    public const string DashboardMlStageStartingServer = "Dashboard_Ml_Stage_StartingServer";
    public const string DashboardMlStageReadingGpu = "Dashboard_Ml_Stage_ReadingGpu";
    public const string DashboardMlStageLoadingTorch = "Dashboard_Ml_Stage_LoadingTorch";
    public const string DashboardMlStageCheckingCuda = "Dashboard_Ml_Stage_CheckingCuda";
    public const string DashboardMlStageTestingGpu = "Dashboard_Ml_Stage_TestingGpu";

    public const string MlStateStopped = "MlState_Stopped";
    public const string MlStateStarting = "MlState_Starting";
    public const string MlStateRunning = "MlState_Running";
    public const string MlStateStopping = "MlState_Stopping";
    public const string MlStateFaulted = "MlState_Faulted";

    public const string MlErrorNotInstalled = "Ml_Err_NotInstalled";
    public const string MlErrorStartFailed = "Ml_Err_StartFailed";
    public const string MlErrorRestartLimit = "Ml_Err_RestartLimit";
    public const string MlErrorBusy = "Ml_Err_Busy";
    public const string MlErrorUnavailable = "Ml_Err_Unavailable";
    public const string MlErrorGeneric = "Ml_Err_Generic";

    public const string MlErrorSessionNotFound = "Ml_Err_SessionNotFound";
    public const string MlErrorInvalidImage = "Ml_Err_InvalidImage";
    public const string MlErrorModelUnavailable = "Ml_Err_ModelUnavailable";
    public const string MlErrorTorchUnavailable = "Ml_Err_TorchUnavailable";
    public const string MlErrorOutOfMemory = "Ml_Err_OutOfMemory";
    public const string InspectionProject = "Inspection_Project";
    public const string InspectionProjectChampion = "Inspection_ProjectChampion";
    public const string InspectionProjectNoChampion = "Inspection_ProjectNoChampion";
    public const string InspectionNoProjects = "Inspection_NoProjects";
    public const string InspectionSource = "Inspection_Source";
    public const string InspectionSourceFolder = "Inspection_SourceFolder";
    public const string InspectionSourceCamera = "Inspection_SourceCamera";
    public const string InspectionChooseFolder = "Inspection_ChooseFolder";
    public const string InspectionNoFolder = "Inspection_NoFolder";
    public const string InspectionCameraIndex = "Inspection_CameraIndex";
    public const string InspectionAutoRecord = "Inspection_AutoRecord";
    public const string InspectionAutoRecordHint = "Inspection_AutoRecordHint";
    public const string InspectionStart = "Inspection_Start";
    public const string InspectionStop = "Inspection_Stop";
    public const string InspectionRecord = "Inspection_Record";
    public const string InspectionShowMask = "Inspection_ShowMask";
    public const string InspectionVerdictOk = "Inspection_VerdictOk";
    public const string InspectionVerdictDefect = "Inspection_VerdictDefect";
    public const string InspectionNoResult = "Inspection_NoResult";
    public const string InspectionDefectType = "Inspection_DefectType";
    public const string InspectionDefectTypeUnknown = "Inspection_DefectTypeUnknown";
    public const string InspectionProbability = "Inspection_Probability";
    public const string InspectionScores = "Inspection_Scores";
    public const string InspectionTimes = "Inspection_Times";
    public const string InspectionModelVersion = "Inspection_ModelVersion";
    public const string InspectionRecorded = "Inspection_Recorded";
    public const string InspectionNotRecorded = "Inspection_NotRecorded";
    public const string InspectionProgress = "Inspection_Progress";
    public const string InspectionCounters = "Inspection_Counters";
    public const string InspectionResults = "Inspection_Results";
    public const string InspectionItemDetail = "Inspection_ItemDetail";
    public const string InspectionItemSkipped = "Inspection_ItemSkipped";
    public const string InspectionSkipFileSize = "Inspection_Skip_FileSize";
    public const string InspectionSkipUnknownFormat = "Inspection_Skip_UnknownFormat";
    public const string InspectionSkipDimensions = "Inspection_Skip_Dimensions";
    public const string InspectionSkipCorrupt = "Inspection_Skip_Corrupt";
    public const string InspectionSkipUnreadable = "Inspection_Skip_Unreadable";
    public const string InspectionSkipNotStored = "Inspection_Skip_NotStored";
    public const string InspectionDone = "Inspection_Done";
    public const string InspectionStopped = "Inspection_Stopped";
    public const string InspectionErrorNoChampion = "Inspection_Err_NoChampion";
    public const string InspectionErrorChampionChanged = "Inspection_Err_ChampionChanged";
    public const string InspectionErrorSessionEnded = "Inspection_Err_SessionEnded";
    public const string InspectionErrorFolder = "Inspection_Err_Folder";
    public const string InspectionErrorNoImages = "Inspection_Err_NoImages";
    public const string InspectionPickerFolderTitle = "Inspection_Picker_FolderTitle";
    public const string HistoryProject = "History_Project";
    public const string HistoryAllProjects = "History_AllProjects";
    public const string HistoryVerdict = "History_Verdict";
    public const string HistoryAllVerdicts = "History_AllVerdicts";
    public const string HistorySource = "History_Source";
    public const string HistoryAllSources = "History_AllSources";
    public const string HistorySourceFolder = "History_SourceFolder";
    public const string HistorySourceCamera = "History_SourceCamera";
    public const string HistoryFrom = "History_From";
    public const string HistoryTo = "History_To";
    public const string HistoryRefresh = "History_Refresh";
    public const string HistoryLoadMore = "History_LoadMore";
    public const string HistoryExport = "History_Export";
    public const string HistoryEmpty = "History_Empty";
    public const string HistoryCameraImage = "History_CameraImage";
    public const string HistoryRowInfo = "History_RowInfo";
    public const string HistorySelectHint = "History_SelectHint";
    public const string HistoryImageMissing = "History_ImageMissing";
    public const string HistoryExporting = "History_Exporting";
    public const string HistoryExported = "History_Exported";
    public const string HistoryExportedTruncated = "History_ExportedTruncated";
    public const string HistoryExportFailed = "History_ExportFailed";
    public const string HistoryPickerCsvTitle = "History_Picker_CsvTitle";
    public const string HistoryPickerCsvFilter = "History_Picker_CsvFilter";
    public const string HistoryInferenceTime = "History_InferenceTime";

    public const string UsersYou = "Users_You";
    public const string UsersStatusActive = "Users_Status_Active";
    public const string UsersStatusDisabled = "Users_Status_Disabled";
    public const string UsersStatusPaused = "Users_Status_Paused";
    public const string UsersDisable = "Users_Disable";
    public const string UsersEnable = "Users_Enable";
    public const string UsersResetTitle = "Users_Reset_Title";
    public const string UsersDisableConfirmTitle = "Users_Disable_ConfirmTitle";
    public const string UsersDisableConfirmMessage = "Users_Disable_ConfirmMessage";
    public const string UsersMessageCreated = "Users_Msg_Created";
    public const string UsersMessageDisabled = "Users_Msg_Disabled";
    public const string UsersMessageEnabled = "Users_Msg_Enabled";
    public const string UsersMessagePasswordReset = "Users_Msg_PasswordReset";
    public const string UsersMessageUnlocked = "Users_Msg_Unlocked";
    public const string UsersErrorUsernameTaken = "Users_Err_UsernameTaken";
    public const string UsersErrorNotFound = "Users_Err_NotFound";
    public const string UsersErrorOwnAccount = "Users_Err_OwnAccount";

    public const string LanguageEnglish = "Language_English";
    public const string LanguageRomanian = "Language_Romanian";
    public const string ThemeLight = "Theme_Light";
    public const string ThemeDark = "Theme_Dark";

    public const string SettingsAutoLockInfo = "Settings_AutoLockInfo";
    public const string SettingsPreferencesNotSaved = "Settings_PreferencesNotSaved";
    public const string SettingsPasswordChanged = "Settings_Password_Changed";
    public const string SettingsPasswordWrongCurrent = "Settings_Password_WrongCurrent";

    public const string ErrorDataRoot = "Error_DataRoot";

    public const string DatasetErrorNotFound = "Dataset_Err_NotFound";
    public const string DatasetErrorArchived = "Dataset_Err_Archived";
    public const string DatasetErrorStorage = "Dataset_Err_Storage";

    public const string ProjectsStatusActive = "Projects_Status_Active";
    public const string ProjectsStatusArchived = "Projects_Status_Archived";
    public const string ProjectsArchive = "Projects_Archive";
    public const string ProjectsRestore = "Projects_Restore";
    public const string ProjectsFormCreateTitle = "Projects_Form_CreateTitle";
    public const string ProjectsFormEditTitle = "Projects_Form_EditTitle";
    public const string ProjectsArchiveConfirmTitle = "Projects_Archive_ConfirmTitle";
    public const string ProjectsArchiveConfirmMessage = "Projects_Archive_ConfirmMessage";
    public const string ProjectsMessageCreated = "Projects_Msg_Created";
    public const string ProjectsMessageSaved = "Projects_Msg_Saved";
    public const string ProjectsMessageArchived = "Projects_Msg_Archived";
    public const string ProjectsMessageRestored = "Projects_Msg_Restored";
    public const string ProjectsErrorInvalidName = "Projects_Err_InvalidName";
    public const string ProjectsErrorInvalidDescription = "Projects_Err_InvalidDescription";
    public const string ProjectsErrorInvalidTestPercent = "Projects_Err_InvalidTestPercent";
    public const string ProjectsErrorInvalidRoi = "Projects_Err_InvalidRoi";
    public const string ProjectsErrorRoiLocked = "Projects_Err_RoiLocked";
    public const string ProjectsErrorInvalidThresholds = "Projects_Err_InvalidThresholds";
    public const string ProjectsErrorNameTaken = "Projects_Err_NameTaken";

    public const string DefectTypesTitle = "DefectTypes_Title";
    public const string DefectTypesStatusActive = "DefectTypes_Status_Active";
    public const string DefectTypesStatusInactive = "DefectTypes_Status_Inactive";
    public const string DefectTypesActivate = "DefectTypes_Activate";
    public const string DefectTypesDeactivate = "DefectTypes_Deactivate";
    public const string DefectTypesMessageAdded = "DefectTypes_Msg_Added";
    public const string DefectTypesMessageSaved = "DefectTypes_Msg_Saved";
    public const string DefectTypesErrorInvalidName = "DefectTypes_Err_InvalidName";
    public const string DefectTypesErrorNameTaken = "DefectTypes_Err_NameTaken";
    public const string DefectTypesErrorLimit = "DefectTypes_Err_Limit";

    public const string DatasetLabelOk = "Dataset_Label_Ok";
    public const string DatasetLabelDefect = "Dataset_Label_Defect";
    public const string DatasetSplitTrain = "Dataset_Split_Train";
    public const string DatasetSplitTest = "Dataset_Split_Test";
    public const string DatasetMarked = "Dataset_Marked";
    public const string DatasetNotMarked = "Dataset_NotMarked";
    public const string DatasetDetailOk = "Dataset_Detail_Ok";
    public const string DatasetDetailDefect = "Dataset_Detail_Defect";
    public const string DatasetFilterAll = "Dataset_Filter_All";
    public const string DatasetSummary = "Dataset_Summary";
    public const string DatasetHintSelectImage = "Dataset_Hint_SelectImage";
    public const string DatasetHintOkImage = "Dataset_Hint_OkImage";
    public const string DatasetHintNoDefectTypes = "Dataset_Hint_NoDefectTypes";
    public const string DatasetMarkAsOk = "Dataset_MarkAsOk";
    public const string DatasetMarkAsDefect = "Dataset_MarkAsDefect";
    public const string DatasetMarkOkConfirmTitle = "Dataset_MarkOk_ConfirmTitle";
    public const string DatasetMarkOkConfirmMessage = "Dataset_MarkOk_ConfirmMessage";
    public const string DatasetDelete = "Dataset_Delete";
    public const string DatasetDeleteConfirmTitle = "Dataset_Delete_ConfirmTitle";
    public const string DatasetDeleteConfirmMessage = "Dataset_Delete_ConfirmMessage";
    public const string DatasetDeleteConfirmTestMessage = "Dataset_Delete_ConfirmTestMessage";
    public const string DatasetSaveMask = "Dataset_SaveMask";
    public const string DatasetDiscard = "Dataset_Discard";
    public const string DatasetUnsavedTitle = "Dataset_Unsaved_Title";
    public const string DatasetUnsavedMessage = "Dataset_Unsaved_Message";
    public const string DatasetImportProgress = "Dataset_Import_Progress";
    public const string DatasetImportSummary = "Dataset_Import_Summary";
    public const string DatasetImportNearDuplicates = "Dataset_Import_NearDuplicates";
    public const string DatasetImportCancelled = "Dataset_Import_Cancelled";
    public const string DatasetImportRejectedHint = "Dataset_Import_RejectedHint";
    public const string DatasetMessageMaskSaved = "Dataset_Msg_MaskSaved";
    public const string DatasetMessageDeleted = "Dataset_Msg_Deleted";
    public const string DatasetErrorNoImagesInFolder = "Dataset_Err_NoImagesInFolder";
    public const string DatasetErrorTooManyFiles = "Dataset_Err_TooManyFiles";
    public const string DatasetErrorCamera = "Dataset_Err_Camera";
    public const string DatasetErrorImageUnreadable = "Dataset_Err_ImageUnreadable";
    public const string DatasetErrorMaskUnreadable = "Dataset_Err_MaskUnreadable";
    public const string DatasetPickerFilesTitle = "Dataset_Picker_FilesTitle";
    public const string DatasetPickerFilesFilter = "Dataset_Picker_FilesFilter";
    public const string DatasetPickerFolderTitle = "Dataset_Picker_FolderTitle";
    public const string DatasetFilterFinding = "Dataset_Filter_Finding";

    public const string EvalStagePreparing = "Eval_Stage_Preparing";
    public const string EvalStageStartingServer = "Eval_Stage_StartingServer";
    public const string EvalStageReadingImages = "Eval_Stage_ReadingImages";
    public const string EvalStageChecking = "Eval_Stage_Checking";
    public const string EvalStageLoadingModel = "Eval_Stage_LoadingModel";
    public const string EvalStageExtractingFeatures = "Eval_Stage_ExtractingFeatures";
    public const string EvalStageCheckingDiversity = "Eval_Stage_CheckingDiversity";
    public const string EvalStageEstimating = "Eval_Stage_Estimating";
    public const string EvalStageSaving = "Eval_Stage_Saving";
    public const string EvalVerdictRed = "Eval_Verdict_Red";
    public const string EvalVerdictYellow = "Eval_Verdict_Yellow";
    public const string EvalVerdictGreen = "Eval_Verdict_Green";
    public const string EvalScore = "Eval_Score";
    public const string EvalStateCurrent = "Eval_State_Current";
    public const string EvalStateOutdated = "Eval_State_Outdated";
    public const string EvalReportHeader = "Eval_ReportHeader";
    public const string EvalHistoryItem = "Eval_History_Item";
    public const string EvalReadinessNotEvaluated = "Eval_Readiness_NotEvaluated";
    public const string EvalReadinessOutdated = "Eval_Readiness_Outdated";
    public const string EvalReadinessBlocked = "Eval_Readiness_Blocked";
    public const string EvalReadinessAllowedWithWarnings = "Eval_Readiness_AllowedWithWarnings";
    public const string EvalReadinessReady = "Eval_Readiness_Ready";
    public const string EvalGroupQuantity = "Eval_Group_Quantity";
    public const string EvalGroupQuality = "Eval_Group_Quality";
    public const string EvalGroupDiversity = "Eval_Group_Diversity";
    public const string EvalGroupEstimate = "Eval_Group_Estimate";
    public const string EvalGroupScore = "Eval_Group_Score";
    public const string EvalGroupNotRun = "Eval_Group_NotRun";
    public const string EvalSkipTorch = "Eval_Skip_Torch";
    public const string EvalSkipBackbone = "Eval_Skip_Backbone";
    public const string EvalSkipNotEnoughData = "Eval_Skip_NotEnoughData";
    public const string EvalSeverityError = "Eval_Severity_Error";
    public const string EvalSeverityWarning = "Eval_Severity_Warning";
    public const string EvalSeverityInfo = "Eval_Severity_Info";
    public const string EvalMessageDone = "Eval_Msg_Done";
    public const string EvalMessageCancelled = "Eval_Msg_Cancelled";
    public const string EvalErrorDatasetChanged = "Eval_Err_DatasetChanged";
    public const string EvalErrorTooManyImages = "Eval_Err_TooManyImages";
    public const string EvalErrorFailed = "Eval_Err_Failed";
    public const string EvalErrorReportUnreadable = "Eval_Err_ReportUnreadable";
    public const string EvalShowImages = "Eval_ShowImages";
    public const string EvalShowImagesPartial = "Eval_ShowImagesPartial";
    public const string EvalEstimatePoint = "Eval_Estimate_Point";
    public const string EvalEstimateTarget = "Eval_Estimate_Target";
    public const string EvalUnknownType = "Eval_UnknownType";
    public const string EvalFindingUnknown = "Eval_F_unknown";
    public const string EvalAdviceEstimateImprovingKnown = "Eval_A_estimate_improving_known";
    public const string EvalAdviceEstimateImprovingUnknown = "Eval_A_estimate_improving_unknown";
    public const string EvalAdviceEstimateFlat = "Eval_A_estimate_flat";
    public const string EvalAdviceEstimateImprovingClose = "Eval_A_estimate_improving_close";

    public const string EvalFindingTooFewOkImages = "Eval_F_too_few_ok_images";
    public const string EvalFindingNoDefectTypes = "Eval_F_no_defect_types";
    public const string EvalFindingTooFewDefectImages = "Eval_F_too_few_defect_images";
    public const string EvalFindingNoOkInTest = "Eval_F_no_ok_in_test";
    public const string EvalFindingNoDefectInTest = "Eval_F_no_defect_in_test";
    public const string EvalFindingDefectTypeNotInTest = "Eval_F_defect_type_not_in_test";
    public const string EvalFindingTestSetTooSmall = "Eval_F_test_set_too_small";
    public const string EvalFindingUnannotatedDefectImages = "Eval_F_unannotated_defect_images";
    public const string EvalFindingDefectTypeImbalance = "Eval_F_defect_type_imbalance";
    public const string EvalFindingUnreadableImage = "Eval_F_unreadable_image";
    public const string EvalFindingUnreadableMask = "Eval_F_unreadable_mask";
    public const string EvalFindingBlurryImages = "Eval_F_blurry_images";
    public const string EvalFindingUnderexposedImages = "Eval_F_underexposed_images";
    public const string EvalFindingOverexposedImages = "Eval_F_overexposed_images";
    public const string EvalFindingLowResolution = "Eval_F_low_resolution";
    public const string EvalFindingInconsistentResolution = "Eval_F_inconsistent_resolution";
    public const string EvalFindingNearDuplicates = "Eval_F_near_duplicates";
    public const string EvalFindingTrainTestLeak = "Eval_F_train_test_leak";
    public const string EvalFindingEmptyMask = "Eval_F_empty_mask";
    public const string EvalFindingTinyMask = "Eval_F_tiny_mask";
    public const string EvalFindingLargeMask = "Eval_F_large_mask";
    public const string EvalFindingUnknownMaskClass = "Eval_F_unknown_mask_class";
    public const string EvalFindingLowDiversity = "Eval_F_low_diversity";
    public const string EvalFindingUnusualImages = "Eval_F_unusual_images";
    public const string EvalFindingTestDiffersFromTrain = "Eval_F_test_differs_from_train";
    public const string EvalFindingEstimateBelowTarget = "Eval_F_estimate_below_target";
    public const string EvalFindingWeakSeparation = "Eval_F_weak_separation";
    public const string EvalFindingMlEnvironmentIncomplete = "Eval_F_ml_environment_incomplete";
    public const string EvalAdviceTooFewOkImages = "Eval_A_too_few_ok_images";
    public const string EvalAdviceNoDefectTypes = "Eval_A_no_defect_types";
    public const string EvalAdviceTooFewDefectImages = "Eval_A_too_few_defect_images";
    public const string EvalAdviceNoOkInTest = "Eval_A_no_ok_in_test";
    public const string EvalAdviceNoDefectInTest = "Eval_A_no_defect_in_test";
    public const string EvalAdviceDefectTypeNotInTest = "Eval_A_defect_type_not_in_test";
    public const string EvalAdviceTestSetTooSmall = "Eval_A_test_set_too_small";
    public const string EvalAdviceUnannotatedDefectImages = "Eval_A_unannotated_defect_images";
    public const string EvalAdviceDefectTypeImbalance = "Eval_A_defect_type_imbalance";
    public const string EvalAdviceUnreadableImage = "Eval_A_unreadable_image";
    public const string EvalAdviceUnreadableMask = "Eval_A_unreadable_mask";
    public const string EvalAdviceBlurryImages = "Eval_A_blurry_images";
    public const string EvalAdviceUnderexposedImages = "Eval_A_underexposed_images";
    public const string EvalAdviceOverexposedImages = "Eval_A_overexposed_images";
    public const string EvalAdviceLowResolution = "Eval_A_low_resolution";
    public const string EvalAdviceInconsistentResolution = "Eval_A_inconsistent_resolution";
    public const string EvalAdviceNearDuplicates = "Eval_A_near_duplicates";
    public const string EvalAdviceTrainTestLeak = "Eval_A_train_test_leak";
    public const string EvalAdviceEmptyMask = "Eval_A_empty_mask";
    public const string EvalAdviceTinyMask = "Eval_A_tiny_mask";
    public const string EvalAdviceLargeMask = "Eval_A_large_mask";
    public const string EvalAdviceUnknownMaskClass = "Eval_A_unknown_mask_class";
    public const string EvalAdviceLowDiversity = "Eval_A_low_diversity";
    public const string EvalAdviceUnusualImages = "Eval_A_unusual_images";
    public const string EvalAdviceTestDiffersFromTrain = "Eval_A_test_differs_from_train";
    public const string EvalAdviceWeakSeparation = "Eval_A_weak_separation";
    public const string EvalAdviceMlEnvironmentIncomplete = "Eval_A_ml_environment_incomplete";

    public const string TrainingMakeChampion = "Training_MakeChampion";
    public const string TrainingStagePreparing = "Training_Stage_Preparing";
    public const string TrainingStageStartingServer = "Training_Stage_StartingServer";
    public const string TrainingStageReadingImages = "Training_Stage_ReadingImages";
    public const string TrainingStageLoadingModels = "Training_Stage_LoadingModels";
    public const string TrainingStagePatchcoreFolds = "Training_Stage_PatchcoreFolds";
    public const string TrainingStageSegformerFolds = "Training_Stage_SegformerFolds";
    public const string TrainingStageUnetppFolds = "Training_Stage_UnetppFolds";
    public const string TrainingStageMetaModel = "Training_Stage_MetaModel";
    public const string TrainingStagePatchcoreFinal = "Training_Stage_PatchcoreFinal";
    public const string TrainingStageSegformerFinal = "Training_Stage_SegformerFinal";
    public const string TrainingStageUnetppFinal = "Training_Stage_UnetppFinal";
    public const string TrainingStageTesting = "Training_Stage_Testing";
    public const string TrainingStageSavingFiles = "Training_Stage_SavingFiles";
    public const string TrainingStageSaving = "Training_Stage_Saving";
    public const string TrainingElapsed = "Training_Elapsed";
    public const string TrainingConfirmWarningsTitle = "Training_ConfirmWarnings_Title";
    public const string TrainingConfirmWarningsMessage = "Training_ConfirmWarnings_Message";
    public const string TrainingConfirmWarningsConfirm = "Training_ConfirmWarnings_Confirm";
    public const string TrainingMessageDone = "Training_Msg_Done";
    public const string TrainingMessageCancelled = "Training_Msg_Cancelled";
    public const string TrainingMessageChampion = "Training_Msg_Champion";
    public const string TrainingErrorGateClosed = "Training_Err_GateClosed";
    public const string TrainingErrorAlreadyRunning = "Training_Err_AlreadyRunning";
    public const string TrainingErrorInspectionRunning = "Training_Err_InspectionRunning";
    public const string TrainingErrorSuperseded = "Training_Err_Superseded";
    public const string TrainingErrorDatasetChanged = "Training_Err_DatasetChanged";
    public const string TrainingErrorInvalidSettings = "Training_Err_InvalidSettings";
    public const string TrainingErrorTooManyImages = "Training_Err_TooManyImages";
    public const string TrainingErrorNotEnoughData = "Training_Err_NotEnoughData";
    public const string TrainingErrorDatasetUnreadable = "Training_Err_DatasetUnreadable";
    public const string TrainingErrorTorchUnavailable = "Training_Err_TorchUnavailable";
    public const string TrainingErrorWeightsUnavailable = "Training_Err_WeightsUnavailable";
    public const string TrainingErrorOutOfMemory = "Training_Err_OutOfMemory";
    public const string TrainingErrorOutputUnavailable = "Training_Err_OutputUnavailable";
    public const string TrainingErrorResultRejected = "Training_Err_ResultRejected";
    public const string TrainingErrorFailed = "Training_Err_Failed";
    public const string TrainingErrorReportUnreadable = "Training_Err_ReportUnreadable";
    public const string TrainingModelVersion = "Training_Model_Version";
    public const string TrainingModelStateChampion = "Training_Model_State_Champion";
    public const string TrainingModelStateChallenger = "Training_Model_State_Challenger";
    public const string TrainingModelStateArchived = "Training_Model_State_Archived";
    public const string TrainingModelCreated = "Training_Model_Created";
    public const string TrainingModelTestImages = "Training_Model_TestImages";
    public const string TrainingModelAccuracy = "Training_Model_Accuracy";
    public const string TrainingModelMissed = "Training_Model_Missed";
    public const string TrainingModelFalseRejects = "Training_Model_FalseRejects";
    public const string TrainingModelAuroc = "Training_Model_Auroc";
    public const string TrainingNotAvailable = "Training_NotAvailable";
    public const string TrainingModelDatasetChanged = "Training_Model_DatasetChanged";
    public const string TrainingTargetMet = "Training_Target_Met";
    public const string TrainingTargetNotSupported = "Training_Target_NotSupported";
    public const string TrainingTargetTestSetTooSmall = "Training_Target_TestSetTooSmall";
    public const string TrainingDefectTypeLine = "Training_DefectType_Line";
    public const string TrainingValidationImages = "Training_Validation_Images";
    public const string TrainingValidationAuroc = "Training_Validation_Auroc";
    public const string TrainingValidationThreshold = "Training_Validation_Threshold";
    public const string TrainingChampionConfirmTitle = "Training_ChampionConfirm_Title";
    public const string TrainingChampionConfirmMessage = "Training_ChampionConfirm_Message";
    public const string TrainingRunStateRunning = "Training_Run_State_Running";
    public const string TrainingRunStateSucceeded = "Training_Run_State_Succeeded";
    public const string TrainingRunStateFailed = "Training_Run_State_Failed";
    public const string TrainingRunStateCancelled = "Training_Run_State_Cancelled";
    public const string TrainingRunStateAbandoned = "Training_Run_State_Abandoned";
    public const string TrainingRunStateInterrupted = "Training_Run_State_Interrupted";
    public const string TrainingRunStateRunningElsewhere = "Training_Run_State_RunningElsewhere";
    public const string TrainingRunStarted = "Training_Run_Started";
    public const string TrainingRunDuration = "Training_Run_Duration";
    public const string TrainingRunModel = "Training_Run_Model";
    public const string TrainingRunSettings = "Training_Run_Settings";
    public const string TrainingRunWarnings = "Training_Run_Warnings";

    public static string ForRole(Role role) => role switch
    {
        Role.Admin => RoleAdmin,
        Role.Operator => RoleOperator,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role."),
    };

    public static string ForPage(AppPage page) => page switch
    {
        AppPage.Dashboard => NavDashboard,
        AppPage.Projects => NavProjects,
        AppPage.Dataset => NavDataset,
        AppPage.Training => NavTraining,
        AppPage.Inspection => NavInspection,
        AppPage.History => NavHistory,
        AppPage.Users => NavUsers,
        AppPage.Settings => NavSettings,
        _ => throw new ArgumentOutOfRangeException(nameof(page), page, "Unknown page."),
    };

    public static string ForLanguage(AppLanguage language) => language switch
    {
        AppLanguage.English => LanguageEnglish,
        AppLanguage.Romanian => LanguageRomanian,
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unknown language."),
    };

    public static string ForTheme(AppTheme theme) => theme switch
    {
        AppTheme.Light => ThemeLight,
        AppTheme.Dark => ThemeDark,
        _ => throw new ArgumentOutOfRangeException(nameof(theme), theme, "Unknown theme."),
    };

    public static string ForMlServerState(MlServerState state) => state switch
    {
        MlServerState.Stopped => MlStateStopped,
        MlServerState.Starting => MlStateStarting,
        MlServerState.Running => MlStateRunning,
        MlServerState.Stopping => MlStateStopping,
        MlServerState.Faulted => MlStateFaulted,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown ML server state."),
    };

    /// <summary>The message shown for a failed ML operation. Server texts are never shown; they go to the log.</summary>
    public static string ForMlError(MlErrorKind kind) => kind switch
    {
        MlErrorKind.NotInstalled => MlErrorNotInstalled,
        MlErrorKind.StartFailed => MlErrorStartFailed,
        MlErrorKind.RestartLimit => MlErrorRestartLimit,
        MlErrorKind.Busy => MlErrorBusy,
        MlErrorKind.SessionNotFound => MlErrorSessionNotFound,
        MlErrorKind.InvalidImage => MlErrorInvalidImage,
        MlErrorKind.ModelUnavailable => MlErrorModelUnavailable,
        MlErrorKind.TorchUnavailable => MlErrorTorchUnavailable,
        MlErrorKind.OutOfMemory => MlErrorOutOfMemory,
        MlErrorKind.Unavailable or MlErrorKind.Timeout or MlErrorKind.HostStopped => MlErrorUnavailable,
        _ => MlErrorGeneric,
    };
}

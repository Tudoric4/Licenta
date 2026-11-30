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
        MlErrorKind.Unavailable or MlErrorKind.Timeout or MlErrorKind.HostStopped => MlErrorUnavailable,
        _ => MlErrorGeneric,
    };
}

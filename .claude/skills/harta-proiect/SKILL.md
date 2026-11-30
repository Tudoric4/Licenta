---
name: harta-proiect
description: Harta proiectului Licenta — unde se află fiecare fișier și ce fișier trebuie modificat pentru o anumită cerință. Folosește-l înainte de a căuta sau citi cod, ori de câte ori utilizatorul cere să schimbi, să adaugi sau să repari ceva în aplicație (login, bază de date, interfață WPF, server Python, modele, dataset, inspecție, feedback), ca să mergi direct la fișierul corect fără să recitești tot proiectul.
---

# Harta proiectului Licenta

Starea curentă a pașilor este în `memory.md`; regulile de lucru și de calitate sunt în
`CLAUDE.md`. Acest fișier răspunde doar la „unde este” și „ce modific”.

**Regulă de întreținere:** la finalul fiecărui pas, orice fișier nou, mutat sau șters se
trece aici. Dacă harta și codul nu se potrivesc, codul are dreptate și harta se corectează.

## Structura repo-ului

| Cale | Ce conține |
|---|---|
| `Licenta.slnx` | Soluția .NET: `Licenta`, `Licenta.Core`, `Licenta.Tests` |
| `Directory.Build.props` | Opțiuni comune de compilare: avertismente ca erori, analizoare, verificarea vulnerabilităților |
| `Directory.Packages.props` | **Toate** versiunile pachetelor NuGet, într-un singur loc |
| `Licenta/` | Aplicația WPF (`net10.0-windows`): ferestre, pagini, servicii de interfață, resurse, pornire |
| `Licenta.Core/` | Servicii, view-model-uri și acces la date, fără WPF (`net10.0`) |
| `Licenta.Tests/` | Teste xUnit, unitare și de integrare |
| `db/` | Migrări SQL, script de instalare, unelte pentru administratorul bazei |
| `ml/` | Serverul Python de ML: pachetul `licenta_ml`, testele lui, mediul virtual (`.venv`, ignorat de git) |
| `docs/plan.md` | Specificația fiecărui pas și deciziile de arhitectură |
| `docs/auth.md` | Proiectarea autentificării și contractul SQL ↔ C# |
| `docs/api.md` | Contractul dintre aplicație și serverul ML: pornirea procesului, token, endpoint-uri, erori, joburi |
| `docs/dataset.md` | Proiecte și dataset: tabele, proceduri, coduri de stare, unde stau fișierele pe disc, copia de lucru, setul fix de test |
| `docs/flux-aplicatie.md` | Schema completă a aplicației (Mermaid) |
| `tools/test-sql.sh` | Pornește SQL Server Express de test în container (doar în cloud) |
| `tools/test-sql.ps1` | Pregătește o instanță LocalDB pentru testele de integrare pe Windows |
| `tools/check-mermaid/` | Verifică randarea diagramelor Mermaid dintr-un fișier Markdown |
| `.claude/skills/pas/` | Protocolul de executare a unui pas („fă pasul N”) |
| `CLAUDE.md` | Reguli de lucru, securitate, performanță, comenzi |
| `memory.md` | La ce pas suntem, decizii, ce e de verificat pe Windows |

## Baza de date (`db/`)

| Fișier | Rol |
|---|---|
| `migrations/001_auth.sql` | Autentificare: tabele, proceduri, permisiuni |
| `migrations/002_users_admin.sql` | Administrarea utilizatorilor (listă, activare, resetare parolă, deblocare) și preferințele per utilizator |
| `migrations/003_projects_dataset.sql` | Proiecte, tipuri de defecte, imagini, adnotări (contract: `docs/dataset.md`) |
| `setup.ps1` | Creează baza, aplică migrările lipsă; `-Reset` o șterge întâi |
| `tools/unlock-user.sql` | Scoate un nume din pauză; rulat manual de administratorul bazei |
| `README.md` | Cum se folosesc scripturile |

Baza: `LicentaDb` pe `localhost\SQLEXPRESS`, autentificare Windows. Aplicația are doar
EXECUTE pe schema `app`.

În `001_auth.sql`, în ordine: tabelele (`SchemaVersion`, `AuthSettings`, `Users`,
`LoginThrottle`, `AuthAttempts`, `Sessions`, `AuthAudit`), funcțiile de validare din
`internal`, saltul fals, sesiunea validă (`tvf_ValidSession`), limitarea încercărilor
(`usp_Throttle_*`), apoi procedurile din `app`: `usp_App_GetState`, `usp_Auth_Begin`,
`usp_Auth_Complete`, `usp_Auth_Logout`, `usp_Session_Get`, `usp_Users_CreateFirstAdmin`,
`usp_Users_Create`, `usp_Users_SetOwnPassword`, și la final rolul `licenta_app`.

În `002_users_admin.sql`: constrângerea de evenimente din jurnal lărgită, tabelul
`UserPreferences`, ajutătorul `internal.usp_Session_RequireAdmin`, apoi procedurile din `app`:
`usp_Users_List`, `usp_Users_SetActive`, `usp_Users_ResetPassword`, `usp_Users_Unlock`,
`usp_Preferences_Get`, `usp_Preferences_Set`. **La final, 002 recreează cu `ALTER PROCEDURE`
toate procedurile din 001** (protecția împotriva apelului într-o tranzacție), deci textul
curent al oricărei proceduri din `app` se citește din 002, nu din 001.

În `003_projects_dataset.sql`: funcția `internal.ufn_IsValidText` (regula de text folosită de
constrângeri și de proceduri), tabelele `Projects`, `DefectTypes`, `Images`, `Annotations`,
vederea indexată `ImageGroupSplits` (un grup de aproape-duplicate are o singură parte), apoi
procedurile din `app`: `usp_Projects_List / _Create / _Update / _SetArchived / _SetRoi`,
`usp_DefectTypes_List / _Add / _Update`, `usp_Images_List / _Add / _SetLabel / _Delete`,
`usp_Annotations_Save / _Delete`. Toate cer o sesiune de Admin.

O migrare aplicată pe un calculator real nu se mai modifică: schimbările vin într-un fișier
nou, `004_….sql`, iar `SchemaInfo.ExpectedVersion` din `Licenta.Core` crește odată cu el.

## Serverul ML (`ml/`)

Contractul este `docs/api.md`; orice schimbare de endpoint, cod de eroare sau variabilă de
mediu se face întâi acolo, apoi în Python și în `Licenta.Core/Ml/`.

| Fișier | Rol |
|---|---|
| `pyproject.toml` | Pachetul `licenta-ml`: dependențele directe (versiuni exacte), configurarea pytest |
| `requirements.lock` | Toate dependențele serverului și ale testelor, cu hash-uri (generat cu `pip-compile`) |
| `requirements-pip.lock` | `pip` însuși, cu hash-uri; se instalează primul |
| `requirements-torch.lock` | PyTorch cu CUDA pentru Windows și dependențele lui, cu hash-uri |
| `setup.ps1` | Creează `ml\.venv` și instalează totul; `-SkipTorch`, `-Recreate` |
| `README.md` | Instalare, rularea testelor, cum este pornit serverul |
| `licenta_ml/server/main.py` | Punctul de intrare (`python -m licenta_ml.server`): setări, socketul pe `127.0.0.1`, linia `LICENTA_ML_READY`, uvicorn, coduri de ieșire |
| `licenta_ml/server/config.py` | Citește și validează variabilele de mediu; scoate token-ul din mediu |
| `licenta_ml/server/security.py` | Filtrul aplicat fiecărei cereri: token (timp constant), antetul `Host`, limita de corp |
| `licenta_ml/server/protocol.py` | Limita de timp pentru antetul unei cereri: conexiunile care nu trimit nimic sunt închise |
| `licenta_ml/server/app.py` | `create_app`: rutele și transformarea oricărei erori în corpul uniform |
| `licenta_ml/server/errors.py` | Tabelul codurilor de eroare (cod → stare HTTP și mesaj generic) |
| `licenta_ml/server/schemas.py` | Modelele pydantic ale cererilor și răspunsurilor |
| `licenta_ml/server/gpu.py` | `/gpu`: citirea plăcii prin NVML, fără PyTorch |
| `licenta_ml/server/jobs.py` | `JobManager`: un singur job activ, progres, anulare, ultimele 20 păstrate |
| `licenta_ml/server/job_kinds.py` | Tipurile de joburi înregistrate; acum doar `environment_check` |
| `licenta_ml/server/lifecycle.py` | Oprirea ordonată (`/shutdown`, semnale) și urmărirea intrării standard (aplicația a dispărut) |
| `licenta_ml/server/paths.py` | `resolve_in_root`: validarea căilor relative la rădăcina de date |
| `tests/` | Teste pytest: securitate, `/health` și `/gpu`, joburi, căi, setări, procesul real pornit ca de aplicație, „fără import de torch” |

## Servicii și view-model-uri (`Licenta.Core/`)

| Fișier | Rol |
|---|---|
| `Auth/IAuthService.cs`, `Auth/AuthService.cs` | Login, logout, primul Admin, creare cont, schimbarea parolei, re-hash, verificarea sesiunii (`CheckSessionAsync`) |
| `Auth/ISessionContext.cs`, `Auth/SessionContext.cs` | Utilizatorul curent și token-ul de sesiune (doar în memorie) |
| `Auth/AuthResults.cs` | Stările întoarse către interfață (`LoginStatus`, `CreateUserStatus`, `ChangePasswordStatus`, `SessionCheck`) |
| `Auth/Role.cs`, `Auth/RoleNames.cs` | Rolurile și numele lor din baza de date |
| `Auth/UsernameRules.cs`, `Auth/PasswordRules.cs` | Regulile de nume și parolă aplicate pe client |
| `Auth/AuthenticatedUser.cs` | Utilizatorul autentificat |
| `Users/IUserAdminService.cs`, `Users/UserAdminService.cs` | Operațiile paginii Users: listă, activare / dezactivare, resetare parolă, deblocare |
| `Ui/IUserPreferencesService.cs`, `Ui/UserPreferencesService.cs` | Limba și tema utilizatorului, păstrate în baza de date |
| `Ui/UserPreferences.cs`, `Ui/PreferenceNames.cs` | `AppLanguage`, `AppTheme` și valorile lor din bază și din configurare |
| `Ui/NavigationPolicy.cs` | **Singurul loc** care spune ce rol vede ce pagină; enum-ul `AppPage` |
| `Ui/UiOptions.cs` | Secțiunea `Ui` din configurare (limbă, temă, minute până la blocare) și validarea ei |
| `Ui/InactivityMonitor.cs` | Timpul de la ultima acțiune a utilizatorului |
| `Ui/TextKeys.cs` | Cheile de text folosite din C# |
| `Ui/UiAbstractions.cs` | Ce cer view-model-urile de la interfață: `ILocalizer`, `IAppearanceService`, `IAppNavigator`, `IDialogService`, `ISessionGuard`, `ViewScope` |
| `ViewModels/LoginViewModel.cs`, `ViewModels/FirstAdminViewModel.cs` | Ecranele de login și de prim administrator |
| `ViewModels/ShellViewModel.cs` | Fereastra principală: paginile permise, blocarea, verificarea periodică a sesiunii, deconectarea |
| `ViewModels/UsersViewModel.cs` | Pagina Users |
| `ViewModels/SettingsViewModel.cs` | Pagina Settings: limbă, temă, schimbarea parolei proprii |
| `ViewModels/DashboardViewModel.cs` | Pagina Dashboard: starea serverului ML și verificarea mediului ML (placa grafică prin NVML, PyTorch prin jobul `environment_check`) |
| `ViewModels/ProjectsViewModel.cs` | Pagina Projects (proiecte, ROI, tipuri de defecte); `DatasetPageViewModel` (baza comună cu pagina Dataset) și `ProjectSelection` (proiectul curent, comun celor două pagini) |
| `ViewModels/DatasetViewModel.cs` | Pagina Dataset: alegerea proiectului, import, filtrul listei, editorul Brush (masca, tipul de defect, salvare), eticheta, ștergerea, camera |
| `ViewModels/PlaceholderPages.cs` | View-model-urile paginilor încă goale: Training, Inspection, History. Training și Inspection pornesc serverul ML din timp (`Prestart`) |
| `ViewModels/Common.cs` | `PageViewModel` (baza paginilor), `Choice<T>`, mesajul comun de „prea multe încercări” |
| `Data/IAuthRepository.cs`, `Data/SqlAuthRepository.cs` | Apelurile către procedurile din migrarea 001; singurul loc cu `SqlClient` |
| `Data/IUserAdminRepository.cs`, `Data/SqlAuthRepository.Admin.cs` | Apelurile către procedurile din migrarea 002 |
| `Data/IDatasetRepository.cs`, `Data/SqlAuthRepository.Dataset.cs` | Apelurile către procedurile din migrarea 003; `DatasetDbStatus` |
| `Data/SqlConnectionFactory.cs` | Creează conexiunile |
| `Data/DatabaseOptions.cs`, `Data/DatabaseOptionsValidator.cs` | Connection string-ul și regulile lui (criptare, certificat) |
| `Data/DataAccessException.cs` | Eroarea de acces la date care ajunge la interfață |
| `Security/IPasswordHasher.cs`, `Security/BCryptPasswordHasher.cs` | BCrypt pe fir de fundal |
| `Security/BcryptCost.cs` | Costul BCrypt acceptat (10–16) |
| `App/IAppStateService.cs`, `App/AppStateService.cs` | Starea bazei la pornire; `SchemaInfo.ExpectedVersion` |
| `Ml/IMlServerHost.cs` | Contractele serverului ML în C#: stările (`MlServerState`), „motivul” (`IMlServerLease`), `IMlServerHost`, și ce pornește efectiv un proces (`IMlServerLauncher`, `IMlServerProcess`) |
| `Ml/MlServerHost.cs` | **Ciclul de viață al serverului ML**: pornire la cerere, numărarea motivelor, temporizatorul de inactivitate, repornirea la cădere și limita ei, oprirea la ieșire |
| `Ml/ProcessMlServerLauncher.cs` | Pornește procesul Python: token nou, variabile de mediu, citirea portului de pe ieșirea standard, primul `/health`, oprirea arborelui de procese; `BoundedLineReader` |
| `Ml/WindowsJobObject.cs` | Job Object-ul care oprește serverul odată cu aplicația, oricum s-ar închide ea |
| `Ml/MlHttpChannel.cs` | Singurul loc care trimite HTTP către server: antetul cu token, limite de timp și de mărime, erorile → `MlServerException` |
| `Ml/MlClient.cs` | `IMlClient`: câte o metodă per endpoint; `RunJobAsync` pornește un job și îl urmărește până la capăt |
| `Ml/MlContracts.cs` | Tipurile din `docs/api.md` (`MlHealth`, `MlGpuInfo`, `MlJob`, `MlEnvironmentReport`) și serializarea lor JSON |
| `Ml/MlServerException.cs` | `MlErrorKind` și excepția care ajunge la view-model-uri |
| `Ml/MlOptions.cs` | Secțiunea `Ml` din configurare (minute până la oprire, folderul serverului, timp maxim de pornire) și validarea ei |
| `Storage/StorageOptions.cs` | Secțiunea `Storage` din configurare: rădăcina de date (implicit `%LOCALAPPDATA%\Licenta\data`) și validarea ei |
| `Storage/DataRootGuard.cs` | Creează rădăcina de date cu drepturi explicite și refuză una pe care alt cont Windows o deține sau o poate modifica; rulat la pornire |
| `Storage/SafeFile.cs` | Acces la fișiere sub rădăcina de date fără a urma legături: forma căii relative, verificarea fiecărui folder, verificarea căii reale a fișierului deschis |
| `Storage/ProjectStore.cs` | `ProjectPaths` (unde stau originalul, copia de lucru și masca) și `IProjectStore` (citire, scriere atomică, ștergere) |
| `Dataset/DatasetModels.cs` | Tipurile datasetului (`ProjectInfo`, `DefectType`, `DatasetImage`, `RegionOfInterest`, enum-urile) și `DatasetRules`: toate limitele și regulile de validare, aceleași ca în bază |
| `Dataset/IDatasetServices.cs` | `IProjectService`, `IDatasetService`, `ICameraService` / `ICameraSession`, `DatasetStatus` și tipurile de rezultat |
| `Dataset/ProjectService.cs` | Proiecte și tipuri de defecte: validare locală, apelul către bază, maparea stărilor |
| `Dataset/DatasetService.cs` | **Importul** (fișiere, folder, cadru de cameră), eticheta, ștergerea, citirea copiei de lucru, încărcarea și salvarea măștii; ordinea „fișier înaintea rândului, rând înaintea ștergerii” |
| `Dataset/ImageProcessor.cs` | Decodarea unui fișier importat (format din conținut, limite verificate din antet), copia de lucru 512×512 (orientare EXIF, ROI, completare cu negru), `PerceptualHash` (dHash), `CameraFrame` |
| `Dataset/SplitPlanner.cs` | **Setul fix de test**: decide o singură dată partea unei imagini noi (grupuri de aproape-duplicate, proporție pe etichetă) |
| `Dataset/MaskDocument.cs` | Masca din editorul Brush (desen, radieră, anulare / refacere, „modificat față de ce e salvat”), `MaskCodec` (PNG cu un canal), `OriginalNames` (curățarea numelui de fișier) |
| `Logging/CoreLog.cs` | Toate mesajele de log din Core |
| `ServiceCollectionExtensions.cs` | `AddLicentaCore` (servicii), `AddLicentaMl` (serverul ML, singleton), `AddLicentaDataset` (proiecte, dataset, fișiere) și `AddLicentaViewModels` (view-model-uri, câte un set per fereastră) |

## Aplicația WPF (`Licenta/`)

Ferestrele și paginile conțin doar ce nu poate face un view-model fără WPF: mută parola din
câmp în view-model, golesc câmpul, mută focusul. Restul este legat prin binding.

| Fișier | Rol |
|---|---|
| `App.xaml`, `App.xaml.cs` | Stilurile WPF-UI; pornire: log, configurare, host și servicii, tratarea globală a excepțiilor, alegerea primei ferestre |
| `Services/WindowNavigator.cs` | Trecerea de la o fereastră la alta, câte un set de servicii per fereastră; închiderea aplicației |
| `Services/AppearanceService.cs` | Aplică limba și tema în toată aplicația |
| `Services/Localizer.cs` | Textele pentru view-model-uri (`ILocalizer`) |
| `Services/DialogService.cs` | Dialogurile de confirmare din fereastra principală |
| `Services/MlServerShutdown.cs` | Oprește serverul ML când se oprește hostul aplicației |
| `Services/FilePicker.cs` | Dialogurile Windows pentru alegerea fișierelor și a folderului de importat |
| `Services/OpenCvCameraService.cs` | Camera (OpenCvSharp4, DirectShow): citire pe fir de fundal, doar ultimul cadru |
| `Views/LoginWindow.xaml` | Login |
| `Views/FirstAdminWindow.xaml` | Crearea primului administrator |
| `Views/ShellWindow.xaml`, `.xaml.cs` | Fereastra principală: bara de titlu cu utilizatorul, meniul lateral, ecranul de blocare; legătura dintre pagini și `AppPage` (`PageMap`) |
| `Views/DashboardPage.xaml` | Pagina Dashboard: cardul „Mediul ML” |
| `Views/ProjectsPage.xaml` | Pagina Projects: lista, formularul de proiect (cu ROI), tipurile de defecte |
| `Views/DatasetPage.xaml`, `.xaml.cs` | Pagina Dataset: bara de import, lista de imagini, editorul, panoul camerei; codul arată doar previzualizarea camerei |
| `Views/MaskCanvas.cs` | Suprafața de desen a uneltei Brush (zoom, mutare, pensulă), `DefectPalette` (culorile tipurilor de defecte), `ThumbnailImage` (miniaturile din listă) |
| `Views/TrainingPage.xaml` … `Views/HistoryPage.xaml` | Paginile încă goale |
| `Views/UsersPage.xaml`, `Views/SettingsPage.xaml` | Paginile Users și Settings |
| `Views/MessageWindow.xaml` | Mesajele de la pornire și de eroare neașteptată (primește doar chei de resurse) |
| `Views/MessageBar.cs` | Bara de mesaj din pagini, vizibilă și pentru cititoarele de ecran |
| `Views/Converters.cs` | Convertoarele folosite în XAML |
| `Resources/Strings.resx`, `Strings.ro.resx` | Textele din interfață, engleză și română |
| `Resources/Texts.cs`, `Resources/LocExtension.cs` | `Texts.Get("Cheie")` în C#, `{loc:Loc Cheie}` în XAML; limba curentă |
| `appsettings.json` | Configurarea: connection string, limbă, temă, minute până la blocare, serverul ML (`Ml`), rădăcina de date (`Storage`) |
| `Licenta.csproj` | Pachetele proiectului (fără versiuni; ele sunt în `Directory.Packages.props`) |
| `AssemblyInfo.cs` | Tema WPF și limba neutră a resurselor |

## Teste (`Licenta.Tests/`)

| Fișier | Ce acoperă |
|---|---|
| `Auth/AuthServiceTests.cs`, `Auth/CheckSessionTests.cs` | Toate stările din `AuthService`, cu depozit și hasher false |
| `Auth/RulesTests.cs`, `Auth/SessionContextTests.cs` | Regulile de nume și parolă; sesiunea |
| `Users/UserAdminServiceTests.cs` | Serviciul paginii Users |
| `Ui/NavigationPolicyTests.cs` | Ce pagini vede fiecare rol |
| `Ui/ResourceFilesTests.cs` | Textele: aceleași chei în ambele limbi, cheile folosite există, niciun text scris direct în XAML |
| `Ui/` (restul) | Setările de interfață, preferințele, monitorul de inactivitate, cheile de text |
| `ViewModels/` | Câte un fișier de teste per view-model |
| `Security/BCryptPasswordHasherTests.cs` | BCrypt real, limitele de cost |
| `Data/DatabaseOptionsTests.cs` | Validarea conexiunii; verificările stricte ale depozitului |
| `App/AppStateServiceTests.cs` | Starea bazei la pornire |
| `Integration/AuthIntegrationTests.cs` | Fluxurile de autentificare pe SQL Server real |
| `Integration/AuthHardeningIntegrationTests.cs` | Atacuri: secrete în planuri, apeluri directe, umplerea jurnalului, expirări |
| `Integration/UserAdminIntegrationTests.cs` | Procedurile din migrarea 002 pe SQL Server real, inclusiv doi administratori care se dezactivează simultan |
| `Integration/UserAdminHardeningIntegrationTests.cs` | Constatările review-ului: interblocări, apeluri într-o tranzacție a apelantului, deblocarea propriului cont |
| `Integration/SqlTestDatabase.cs` | Baza de test, contul cu drepturi minime, atributele `SqlFact` / `SqlTheory` |
| `Integration/MlServerIntegrationTests.cs` | Partea C# cu serverul Python real (pornire la cerere, token, job, oprire la inactivitate); rulează doar cu `LICENTA_TEST_ML` setat; atributul `MlFact` |
| `Ml/MlServerHostTests.cs` | Ciclul de viață al serverului ML, cu lansator și ceas false |
| `Ml/` (restul) | Clientul și canalul HTTP pe un server fals, contractele JSON, opțiunile, lansatorul (fără proces), înregistrarea serviciilor |
| `Storage/` | Validarea rădăcinii de date, `DataRootGuard`, `SafeFile` și `ProjectStore` pe foldere reale (inclusiv joncțiuni) |
| `Dataset/` | Regulile, prelucrarea imaginilor, amprenta, `SplitPlanner`, `MaskDocument`, `MaskCodec`, serviciile de proiecte și dataset cu depozit și stocare false |
| `Integration/DatasetIntegrationTests.cs` | Procedurile din migrarea 003 pe SQL Server real: fiecare stare din contract |
| `Integration/DatasetHardeningIntegrationTests.cs` | Atacuri și invariante: acces direct la tabele, `Split` nemodificabil, grupuri, curse între apeluri simultane |
| `Integration/CapturingAuthRepository.cs` | Reține ce trimite clientul, pentru testul cu planurile |
| `Fakes/` | Servicii, depozite, localizator, navigator și ceas false; pentru ML: `FakeMlServerHost`, `FakeMlClient`, `FakeMlServerLauncher` (cu `FakeMlServerProcess`) |

## Vreau să schimb… → merg la…

| Cerință | Fișier |
|---|---|
| Numărul de încercări, durata pauzei, expirarea sesiunii, costul BCrypt | Valorile implicite din `INSERT INTO dbo.AuthSettings` în `db/migrations/001_auth.sql`; pe o bază existentă, rândul din `dbo.AuthSettings` |
| Regulile de nume de utilizator | `Licenta.Core/Auth/UsernameRules.cs` **și** `internal.ufn_NormalizeUsername` din migrare; trebuie să rămână identice |
| Regulile de parolă | `Licenta.Core/Auth/PasswordRules.cs` (doar pe client) |
| O procedură stocată sau un tabel | `db/migrations/` (migrare nouă: bazele instalate nu se modifică altfel; regulile sunt în `db/README.md`), apoi `docs/auth.md`, interfața și implementarea din `Licenta.Core/Data/`, lista `AllProcedures` din `Integration/UserAdminHardeningIntegrationTests.cs` |
| Ce pagini vede un rol | `Licenta.Core/Ui/NavigationPolicy.cs` (și testul lui) |
| O pagină nouă în meniu | `AppPage` și `NavigationPolicy` în `Ui/NavigationPolicy.cs`, cheia `Nav_…` în `Ui/TextKeys.cs` și în resurse, view-model în `Licenta.Core/ViewModels/`, pagina în `Licenta/Views/`, `PageMap` din `Views/ShellWindow.xaml.cs`, înregistrările din `ServiceCollectionExtensions.cs` și `App.xaml.cs` |
| Ce face pagina Users | `Licenta.Core/ViewModels/UsersViewModel.cs`, `Licenta.Core/Users/UserAdminService.cs`; aspectul în `Licenta/Views/UsersPage.xaml` |
| Blocarea la inactivitate | Durata: `Ui:AutoLockMinutes` în `appsettings.json` (1–60). Logica: `ShellViewModel` (`LockIfIdle`, `UnlockAsync`, `RunWatchAsync`). Ce se consideră activitate: `OnPreProcessInput` din `Views/ShellWindow.xaml.cs` |
| Cât de des se verifică sesiunea pe server | `ShellViewModel.WatchInterval` și `SessionCheckEveryTicks` |
| Ce face login-ul, logout-ul, crearea de conturi | `Licenta.Core/Auth/AuthService.cs` |
| După câte minute fără activitate se oprește serverul ML | `Ml:IdleShutdownMinutes` în `appsettings.json` (1–120) |
| Unde este căutat serverul ML (folderul cu `.venv`) | `Ml:ServerDirectory` în `appsettings.json`; relativ la executabil |
| Cât poate dura pornirea serverului ML | `Ml:StartupTimeoutSeconds` (5–300) |
| Unde stau imaginile și modelele pe disc | `Storage:DataRoot` în `appsettings.json`; așezarea fișierelor unui proiect: `ProjectPaths` din `Licenta.Core/Storage/ProjectStore.cs` |
| Ce rădăcină de date este acceptată la pornire | `Licenta.Core/Storage/DataRootGuard.cs` |
| O limită a importului (mărimea fișierului, pixeli, lungimi de nume, procentul de test, numărul de tipuri de defecte) | `DatasetRules` din `Licenta.Core/Dataset/DatasetModels.cs` **și** constrângerile / verificările din `db/migrations/` (migrare nouă); trebuie să rămână identice; întâi `docs/dataset.md` |
| Ce formate de imagine sunt acceptate | `ImageFormat` și `ImageProcessor.ToFormat`, `ProjectPaths.Extension`, constrângerea `CK_Images_Format` (migrare nouă), lista din `Services/FilePicker.cs` și din `DatasetService.ImageExtensions` |
| Cum se face copia de lucru 512×512 (ROI, orientare, completare) | `Licenta.Core/Dataset/ImageProcessor.cs` |
| Cum se împart imaginile între antrenare și test, ce înseamnă „aproape-duplicat” | `Licenta.Core/Dataset/SplitPlanner.cs` (`NearDuplicateBits`, `MaxGroupSize`) și `PerceptualHash`; întâi `docs/dataset.md` |
| Ce face importul pas cu pas, ce se întâmplă la o eroare | `DatasetService.ImportAsync` și `ImportOneAsync` |
| Unealta Brush: cum se desenează, anulare / refacere | Logica: `Licenta.Core/Dataset/MaskDocument.cs`. Mouse, zoom, culori: `Licenta/Views/MaskCanvas.cs` |
| Ce face pagina Projects / Dataset | `Licenta.Core/ViewModels/ProjectsViewModel.cs` / `DatasetViewModel.cs`; aspectul în `Licenta/Views/ProjectsPage.xaml` / `DatasetPage.xaml` |
| O procedură a proiectelor sau a datasetului | `docs/dataset.md`, apoi o migrare nouă în `db/migrations/`, `Data/IDatasetRepository.cs` și `Data/SqlAuthRepository.Dataset.cs`, lista `AllProcedures` din `Integration/UserAdminHardeningIntegrationTests.cs` |
| Camera (ce dispozitiv, cum se citește) | `Licenta/Services/OpenCvCameraService.cs`; ce face aplicația cu un cadru: `DatasetService.ImportFrameAsync` |
| Când pornește, când se oprește și când este repornit serverul ML | `Licenta.Core/Ml/MlServerHost.cs`; limita de căderi: `MaxFailuresInWindow`, `FailureWindow` |
| Cum este pornit procesul Python (argumente, variabile de mediu, token) | `Licenta.Core/Ml/ProcessMlServerLauncher.cs` și `ml/licenta_ml/server/config.py`; întâi `docs/api.md` |
| Un endpoint nou al serverului ML | `docs/api.md`, apoi `ml/licenta_ml/server/app.py` și `schemas.py`, apoi `Ml/MlContracts.cs` (tipul și `MlJsonContext`) și `Ml/MlClient.cs` |
| Un tip nou de job | `docs/api.md`, apoi o funcție și un model de parametri înregistrate în `ml/licenta_ml/server/job_kinds.py`; din C# se pornește cu `IMlClient.RunJobAsync` |
| Un cod de eroare nou al serverului ML | `docs/api.md`, `ml/licenta_ml/server/errors.py`, maparea din `MlHttpChannel.CreateFailureAsync`; mesajul pentru utilizator: `TextKeys.ForMlError` |
| Ce pagini pornesc serverul ML din timp | `OnNavigatedToAsync` din view-model-ul paginii (`ViewModels/PlaceholderPages.cs`): apel `IMlServerHost.Prestart()` |
| Ce arată și ce verifică Dashboard-ul | `Licenta.Core/ViewModels/DashboardViewModel.cs`; aspectul în `Licenta/Views/DashboardPage.xaml` |
| O dependență Python | `ml/pyproject.toml` (versiune exactă), apoi regenerarea `ml/requirements.lock` cu `pip-compile --generate-hashes` și `pip-audit` |
| Un rol nou | `Auth/Role.cs`, `Auth/RoleNames.cs`, constrângerea `CK_Users_Role` și verificările de rol din proceduri |
| Connection string-ul | `Licenta/appsettings.json`; local, `appsettings.Local.json` lângă executabil (ignorat de git) |
| Ce conexiuni sunt acceptate | `Licenta.Core/Data/DatabaseOptionsValidator.cs` |
| Un text din interfață | `Licenta/Resources/Strings.resx` și `Strings.ro.resx`, aceeași cheie în ambele; dacă este folosit din C#, și constanta din `Licenta.Core/Ui/TextKeys.cs` |
| Limba și tema implicite (ecranul de login, utilizatorii care nu au ales) | `Ui:Language` (`en` sau `ro`) și `Ui:Theme` (`Light` sau `Dark`) în `appsettings.json` |
| Cum se aplică limba și tema | `Licenta/Services/AppearanceService.cs`; limba curentă stă în `Licenta/Resources/Texts.cs`, nu în cultura firului |
| O limbă nouă | `AppLanguage` și `PreferenceNames` în `Licenta.Core/Ui/`, un fișier `Strings.<cod>.resx`, constrângerea `CK_UserPreferences_Language` (migrare nouă), `SettingsViewModel` |
| Aspectul unei ferestre sau pagini | `Licenta/Views/<Nume>.xaml`; stilurile comune sunt în `Licenta/App.xaml` |
| Ce se întâmplă la pornire (bază inaccesibilă, prima rulare) | `Licenta/App.xaml.cs`, metodele `Configure` și `StartAsync` |
| Ce servicii există și cât trăiesc | `Licenta/App.xaml.cs`, metoda `BuildHost`; `Licenta.Core/ServiceCollectionExtensions.cs` |
| Unde și cât se păstrează logul | `Licenta/App.xaml.cs`, metoda `InitializeLogging` |
| Un mesaj de log din servicii | `Licenta.Core/Logging/CoreLog.cs` |
| Versiunea unui pachet NuGet | `Directory.Packages.props` |
| Un pachet nou | `Directory.Packages.props` (versiunea) și `.csproj`-ul proiectului (referința) |
| Ce fișiere nu ajung în repo | `.gitignore`, secțiunea „Proiect Licenta” de la final |
| Schema aplicației | `docs/flux-aplicatie.md`, apoi `node tools/check-mermaid/check.js docs/flux-aplicatie.md` |
| Ce conține un pas sau o decizie de arhitectură | `docs/plan.md` |
| Cum se execută un pas (ordinea verificărilor, commit, push) | `.claude/skills/pas/SKILL.md` |

## Unde vor sta lucrurile care încă nu există

Orientativ, ca fișierele noi să ajungă de la început la locul lor; detaliile sunt în
`docs/plan.md`. Se înlocuiește cu căile reale pe măsură ce apar.

| Zonă | Loc planificat | Pas |
|---|---|---|
| Evaluarea datasetului | `ml/licenta_ml/dataset_quality/`; pagina Dataset primește raportul | 5 |
| Modele și antrenare | `ml/licenta_ml/models/`, `ml/licenta_ml/training/` | 6 |
| Inferență | `ml/licenta_ml/inference/` | 7 |
| Re-antrenare, Champion / Challenger | `ml/licenta_ml/retraining/` | 8 |

## Comenzi

Toate comenzile de build, test și verificare sunt în `CLAUDE.md`, secțiunea „Comenzi”.

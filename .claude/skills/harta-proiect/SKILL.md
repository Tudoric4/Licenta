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
| `Licenta/` | Aplicația WPF (`net10.0-windows`): ferestre, resurse, pornire |
| `Licenta.Core/` | Servicii și acces la date, fără WPF (`net10.0`) |
| `Licenta.Tests/` | Teste xUnit, unitare și de integrare |
| `db/` | Migrări SQL, script de instalare, unelte pentru administratorul bazei |
| `ml/` | Serverul Python de ML — gol până la Pasul 3 |
| `docs/plan.md` | Specificația fiecărui pas și deciziile de arhitectură |
| `docs/auth.md` | Proiectarea autentificării și contractul SQL ↔ C# |
| `docs/flux-aplicatie.md` | Schema completă a aplicației (Mermaid) |
| `tools/test-sql.sh` | Pornește SQL Server Express de test în container (doar în cloud) |
| `tools/check-mermaid/` | Verifică randarea diagramelor Mermaid dintr-un fișier Markdown |
| `.claude/skills/pas/` | Protocolul de executare a unui pas („fă pasul N”) |
| `CLAUDE.md` | Reguli de lucru, securitate, performanță, comenzi |
| `memory.md` | La ce pas suntem, decizii, ce e de verificat pe Windows |

## Baza de date (`db/`)

| Fișier | Rol |
|---|---|
| `migrations/001_auth.sql` | Tot ce ține de autentificare: tabele, proceduri, permisiuni |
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

O migrare aplicată pe un calculator real nu se mai modifică: schimbările vin într-un fișier
nou, `002_….sql`, iar `SchemaInfo.ExpectedVersion` din `Licenta.Core` crește odată cu el.

## Servicii (`Licenta.Core/`)

| Fișier | Rol |
|---|---|
| `Auth/IAuthService.cs`, `Auth/AuthService.cs` | Login, logout, primul Admin, creare cont, schimbarea parolei, re-hash |
| `Auth/ISessionContext.cs`, `Auth/SessionContext.cs` | Utilizatorul curent și token-ul de sesiune (doar în memorie) |
| `Auth/AuthResults.cs` | Stările întoarse către interfață (`LoginStatus`, `CreateUserStatus`, `ChangePasswordStatus`) |
| `Auth/Role.cs`, `Auth/RoleNames.cs` | Rolurile și numele lor din baza de date |
| `Auth/UsernameRules.cs`, `Auth/PasswordRules.cs` | Regulile de nume și parolă aplicate pe client |
| `Auth/AuthenticatedUser.cs` | Utilizatorul autentificat |
| `Data/IAuthRepository.cs`, `Data/SqlAuthRepository.cs` | Apelurile către procedurile stocate; singurul loc cu `SqlClient` |
| `Data/SqlConnectionFactory.cs` | Creează conexiunile |
| `Data/DatabaseOptions.cs`, `Data/DatabaseOptionsValidator.cs` | Connection string-ul și regulile lui (criptare, certificat) |
| `Data/DataAccessException.cs` | Eroarea de acces la date care ajunge la interfață |
| `Security/IPasswordHasher.cs`, `Security/BCryptPasswordHasher.cs` | BCrypt pe fir de fundal |
| `Security/BcryptCost.cs` | Costul BCrypt acceptat (10–16) |
| `App/IAppStateService.cs`, `App/AppStateService.cs` | Starea bazei la pornire; `SchemaInfo.ExpectedVersion` |
| `Logging/CoreLog.cs` | Toate mesajele de log din Core |
| `ServiceCollectionExtensions.cs` | `AddLicentaCore`: înregistrarea serviciilor |

## Aplicația WPF (`Licenta/`)

| Fișier | Rol |
|---|---|
| `App.xaml`, `App.xaml.cs` | Pornire: configurare, log, servicii, tratarea globală a excepțiilor, alegerea primei ferestre |
| `WindowNavigator.cs` | Trecerea de la o fereastră la alta; închiderea aplicației |
| `Dialogs.cs` | Ferestrele de mesaj (primesc doar chei de resurse) |
| `LoginWindow.xaml`, `.xaml.cs` | Login |
| `FirstAdminWindow.xaml`, `.xaml.cs` | Crearea primului administrator |
| `MainWindow.xaml`, `.xaml.cs` | Fereastra principală, minimă până la Pasul 2 |
| `Resources/Strings.resx`, `Strings.ro.resx` | Textele din interfață, engleză și română |
| `Resources/Texts.cs`, `Resources/LocExtension.cs` | `Texts.Get("Cheie")` în C#, `{loc:Loc Cheie}` în XAML |
| `appsettings.json` | Configurarea: connection string, limbă |
| `Licenta.csproj` | Pachetele proiectului (fără versiuni; ele sunt în `Directory.Packages.props`) |
| `AssemblyInfo.cs` | Tema WPF și limba neutră a resurselor |

## Teste (`Licenta.Tests/`)

| Fișier | Ce acoperă |
|---|---|
| `Auth/AuthServiceTests.cs` | Toate stările din `AuthService`, cu depozit și hasher false |
| `Auth/RulesTests.cs`, `Auth/SessionContextTests.cs` | Regulile de nume și parolă; sesiunea |
| `Security/BCryptPasswordHasherTests.cs` | BCrypt real, limitele de cost |
| `Data/DatabaseOptionsTests.cs` | Validarea conexiunii; verificările stricte ale depozitului |
| `App/AppStateServiceTests.cs` | Starea bazei la pornire |
| `Integration/AuthIntegrationTests.cs` | Fluxurile complete pe SQL Server real |
| `Integration/AuthHardeningIntegrationTests.cs` | Atacuri: secrete în planuri, apeluri directe, umplerea jurnalului, expirări |
| `Integration/SqlTestDatabase.cs` | Baza de test, contul cu drepturi minime, atributele `SqlFact` / `SqlTheory` |
| `Integration/CapturingAuthRepository.cs` | Reține ce trimite clientul, pentru testul cu planurile |
| `Fakes/` | Depozit, hasher și logger false |

## Vreau să schimb… → merg la…

| Cerință | Fișier |
|---|---|
| Numărul de încercări, durata pauzei, expirarea sesiunii, costul BCrypt | Valorile implicite din `INSERT INTO dbo.AuthSettings` în `db/migrations/001_auth.sql`; pe o bază existentă, rândul din `dbo.AuthSettings` |
| Regulile de nume de utilizator | `Licenta.Core/Auth/UsernameRules.cs` **și** `internal.ufn_NormalizeUsername` din migrare; trebuie să rămână identice |
| Regulile de parolă | `Licenta.Core/Auth/PasswordRules.cs` (doar pe client) |
| O procedură stocată sau un tabel de autentificare | `db/migrations/` (migrare nouă dacă baza e deja instalată), apoi `docs/auth.md`, `Data/IAuthRepository.cs`, `Data/SqlAuthRepository.cs` |
| Ce face login-ul, logout-ul, crearea de conturi | `Licenta.Core/Auth/AuthService.cs` |
| Un rol nou | `Auth/Role.cs`, `Auth/RoleNames.cs`, constrângerea `CK_Users_Role` și verificările de rol din proceduri |
| Connection string-ul | `Licenta/appsettings.json`; local, `appsettings.Local.json` lângă executabil (ignorat de git) |
| Ce conexiuni sunt acceptate | `Licenta.Core/Data/DatabaseOptionsValidator.cs` |
| Un text din interfață | `Licenta/Resources/Strings.resx` și `Strings.ro.resx`, aceeași cheie în ambele |
| Limba implicită | `Ui:Language` în `appsettings.json` (`en` sau `ro`) |
| Cum se aplică limba la pornire | `Licenta/App.xaml.cs`, metodele `Configure` și `ApplyCulture` (doar din cod sincron, nu dintr-o metodă `async`) |
| Aspectul ferestrei de login sau al celei de prim Admin | `Licenta/LoginWindow.xaml`, `Licenta/FirstAdminWindow.xaml` |
| Ce se întâmplă la pornire (bază inaccesibilă, prima rulare) | `Licenta/App.xaml.cs`, metoda `StartAsync` |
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
| Pagini | `Licenta/Views/` | 2 |
| View-model-uri | `Licenta.Core/ViewModels/` | 2 |
| Proceduri pentru administrarea utilizatorilor | `db/migrations/002_….sql` | 2 |
| Contractul API | `docs/api.md` | 3 |
| Server API, joburi, token | `ml/server/` | 3 |
| Pornirea serverului și clientul HTTP | `Licenta.Core/Ml/` | 3 |
| Evaluarea datasetului | `ml/dataset_quality/` | 5 |
| Modele și antrenare | `ml/models/`, `ml/training/` | 6 |
| Inferență | `ml/inference/` | 7 |
| Re-antrenare, Champion / Challenger | `ml/retraining/` | 8 |
| Teste Python | `ml/tests/` | de la 3 |

## Comenzi

Toate comenzile de build, test și verificare sunt în `CLAUDE.md`, secțiunea „Comenzi”.

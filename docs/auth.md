# Autentificare și sesiuni — proiectare și contract

Document de referință pentru Pasul 1. Partea SQL (`db/migrations/001_auth.sql`) și partea C#
(`Licenta.Core/Auth`) se scriu după acest contract. Dacă una dintre ele trebuie să devieze,
se corectează întâi documentul.

## Problema de rezolvat

Aplicația este un client desktop care se conectează direct la SQL Server cu contul Windows al
utilizatorului. Oricine are acel cont poate deschide și SSMS. De aceea **baza de date nu
poate avea încredere în client**: tot ce contează pentru securitate se decide în baza de date.

Consecințe:

1. Clientul nu primește niciodată hash-ul parolei. Baza de date face verificarea.
2. Clientul nu poate declara singur „login reușit”. Baza de date emite sesiunea.
3. Operațiile rezervate unui Admin cer un token de sesiune, iar rolul este citit de baza de
   date din sesiune, nu primit de la client.
4. Rolul aplicației (`licenta_app`) are doar EXECUTE pe schema `app`. Nu are niciun drept pe
   tabele și nici pe schema `internal`.

## Cum se verifică parola

SQL Server nu are BCrypt, iar parola în clar nu trebuie să ajungă în baza de date. Soluția:

- La crearea parolei, clientul generează un salt BCrypt (cost 12) și calculează
  `proof = BCrypt(parolă, salt)` în modul „enhanced” (SHA-384 înainte de BCrypt, ca parolele
  de peste 72 de octeți să nu fie trunchiate). `proof` este șirul standard de 60 de caractere.
- Baza de date păstrează **saltul** și **`SHA2_256(proof)`** (numit *verifier*). Nu păstrează
  `proof`.
- La login, clientul cere saltul, recalculează `proof` și îl trimite. Baza de date compară
  `SHA2_256(proof)` cu verifier-ul.

Proprietăți:

- Cine citește tabela `Users` (o copie de siguranță furată, de exemplu) nu se poate
  autentifica cu ce găsește acolo: îi trebuie `proof`, nu hash-ul lui.
- Ghicirea parolei pornind de la datele din tabel costă tot un BCrypt per încercare.
- Saltul nu este secret. Pentru un nume inexistent, baza de date întoarce un salt fals, dar
  stabil (derivat dintr-un secret al instalării și din nume), ca să nu se poată afla ce
  conturi există.
- `proof` circulă doar pe conexiunea criptată (`Encrypt=True`) și nu se scrie în log.

## Limitarea încercărilor

- Contorul se ține în `dbo.LoginThrottle`, **pe numele tastat** (normalizat), indiferent dacă
  există contul. Un cont real și unul inexistent se comportă identic.
- **Încercarea se numără la `usp_Auth_Begin`, înainte de verificare.** Astfel cererile
  trimise în paralel nu pot depăși limita.
- Se acordă cel mult `MaxFailedAttempts` (5) verificări. Următoarea cerere pune pauza.
- Pauza: `BaseLockoutSeconds` (60) × 2^nivel, cel mult `MaxLockoutSeconds` (900). Nivelul
  crește la fiecare pauză.
- După `FailureWindowSeconds` (900) fără încercări, contorul și nivelul se șterg.
- Un login reușit șterge contorul și nivelul.
- Nu există blocare permanentă.

## Obiecte în baza de date

Scriptul nu conține `USE` și nici comenzi specifice `sqlcmd`; rulează în baza de date curentă.
Loturile sunt separate prin `GO` pe linie proprie.

Scheme: `dbo` (tabele), `app` (proceduri apelabile de client), `internal` (funcții și
proceduri ajutătoare, fără niciun drept acordat). Toate au proprietar `dbo`, ca lanțul de
proprietate să permită procedurilor accesul la tabele.

Tabele:

| Tabel | Conținut |
|---|---|
| `dbo.SchemaVersion` | `Version` (PK), `AppliedAt`, `Description` |
| `dbo.AuthSettings` | Un singur rând: `MaxFailedAttempts` 5, `BaseLockoutSeconds` 60, `MaxLockoutSeconds` 900, `FailureWindowSeconds` 900, `AttemptLifetimeSeconds` 120, `SessionIdleMinutes` 60, `SessionAbsoluteHours` 12, `BcryptWorkFactor` 12, `EnumerationSecret` binary(32) generat aleatoriu la instalare |
| `dbo.Users` | `UserId` (identity, PK), `Username` nvarchar(50), `UsernameKey` (majuscule, unic), `PasswordSalt` varchar(29), `PasswordVerifier` binary(32), `Role` varchar(20) cu CHECK (`Admin`, `Operator`), `IsActive` bit, `CreatedAt`, `CreatedByUserId`, `PasswordChangedAt`, `LastLoginAt` |
| `dbo.LoginThrottle` | `UsernameKey` (PK), `FailedCount`, `LockoutLevel`, `LastAttemptAt`, `LockoutEnd` |
| `dbo.AuthAttempts` | `AttemptId` uniqueidentifier (PK), `UsernameKey`, `UserId` (nul pentru nume inexistent), `CreatedAt`, `ConsumedAt` |
| `dbo.Sessions` | `SessionId` (PK), `TokenHash` binary(32) unic = `SHA2_256(token)`, `UserId`, `CreatedAt`, `LastSeenAt`, `ExpiresAt`, `RevokedAt`, `Machine` |
| `dbo.AuthAudit` | `AuditId` bigint (PK), `OccurredAt`, `EventType` varchar(30), `UsernameKey`, `UserId`, `ActorUserId`, `Machine`, `DbLogin` (implicit `ORIGINAL_LOGIN()`) |

Toate momentele sunt UTC (`SYSUTCDATETIME()`).

Reguli de validare, aplicate în proceduri:

- **Nume de utilizator:** după eliminarea spațiilor de la capete, 3–50 de caractere, doar
  `A-Z a-z 0-9 . _ -` (comparație binară, ca literele cu diacritice să nu treacă drept litere
  simple). Parametrul este `nvarchar(100)` tocmai ca un nume prea lung să fie respins, nu
  tăiat. `UsernameKey` = numele cu majuscule.
- **Salt:** exact 29 de caractere: `$2a$`, `$2b$` sau `$2y$`, două cifre de cost, `$`, apoi 22
  de caractere din alfabetul BCrypt (`./A-Za-z0-9`). Pentru o parolă nouă, costul trebuie să
  fie cel puțin `BcryptWorkFactor`.
- **Proof:** exact 60 de caractere, începe cu saltul, restul din alfabetul BCrypt.

Proceduri din schema `app`. Fiecare întoarce exact un set de rezultate cu un rând, dacă nu
scrie altfel.

| Procedură | Parametri | Rezultat |
|---|---|---|
| `usp_App_GetState` | — | `SchemaVersion` int, `HasUsers` bit, `BcryptWorkFactor` tinyint |
| `usp_Auth_Begin` | `@Username` nvarchar(100) | `Status` tinyint: 0 continuă, 1 în pauză, 2 date invalide; `AttemptId` uniqueidentifier; `Salt` varchar(29); `RetryAfterSeconds` int |
| `usp_Auth_Complete` | `@AttemptId` uniqueidentifier, `@Proof` varchar(100), `@Machine` nvarchar(64) = NULL | `Status` tinyint: 0 reușit, 1 date greșite; `SessionToken` binary(32); `UserId` int; `Username` nvarchar(50); `Role` varchar(20); `NeedsRehash` bit; `RetryAfterSeconds` int (completat dacă această greșeală a pus pauza) |
| `usp_Auth_Logout` | `@SessionToken` binary(32) | fără rezultat; nu dă eroare pentru token necunoscut |
| `usp_Session_Get` | `@SessionToken` binary(32) | un rând dacă sesiunea este validă: `UserId`, `Username`, `Role`, `PasswordSalt`; zero rânduri altfel. Actualizează `LastSeenAt` |
| `usp_Users_CreateFirstAdmin` | `@Username` nvarchar(100), `@Salt` varchar(29), `@Proof` varchar(100), `@Machine` nvarchar(64) = NULL | `Status` tinyint: 0 creat, 1 există deja utilizatori, 2 date invalide; `UserId` int |
| `usp_Users_Create` | `@SessionToken` binary(32), `@Username` nvarchar(100), `@Role` varchar(20), `@Salt` varchar(29), `@Proof` varchar(100) | `Status` tinyint: 0 creat, 1 neautorizat, 2 nume existent, 3 date invalide; `UserId` int |
| `usp_Users_SetOwnPassword` | `@SessionToken` binary(32), `@CurrentProof` varchar(100), `@NewSalt` varchar(29), `@NewProof` varchar(100) | `Status` tinyint: 0 schimbată, 1 neautorizat, 2 parola curentă greșită, 3 date invalide |

Detalii de comportament:

- `usp_Auth_Begin`: cu `Status` 0 întoarce `AttemptId` și `Salt` (real sau fals); cu 1 întoarce
  doar `RetryAfterSeconds`; cu 2 nu atinge contorul. Face și curățenie oportunistă: încercări
  mai vechi de 10 minute, contoare expirate, sesiuni expirate de peste 7 zile (cel mult câteva
  sute de rânduri pe apel).
- `usp_Auth_Complete`: o încercare se poate folosi o singură dată și doar în
  `AttemptLifetimeSeconds`. Încercare necunoscută, expirată sau deja folosită → `Status` 1.
  Reușește doar dacă utilizatorul există, este activ și verifier-ul se potrivește. Token-ul de
  sesiune are 32 de octeți aleatorii (`CRYPT_GEN_RANDOM`); în tabel se păstrează doar hash-ul
  lui. `NeedsRehash` = 1 când costul din saltul stocat diferă de `BcryptWorkFactor`.
- O sesiune este validă dacă nu este revocată, `ExpiresAt` nu a trecut, ultima activitate este
  mai recentă de `SessionIdleMinutes` și utilizatorul este activ.
- `usp_Users_CreateFirstAdmin` reușește doar dacă tabela `Users` este goală; verificarea și
  inserarea sunt în aceeași tranzacție, cu blocare, ca două apeluri simultane să nu creeze doi
  administratori.
- `usp_Users_Create` cere o sesiune validă cu rolul `Admin`. Un apel neautorizat se scrie în
  jurnal.
- `usp_Users_SetOwnPassword` cere sesiune validă **și** `proof`-ul parolei curente; un token
  furat nu ajunge pentru schimbarea parolei. O parolă curentă greșită se numără la contorul de
  încercări al acelui utilizator. După schimbare, celelalte sesiuni ale utilizatorului sunt
  revocate. Folosită și pentru re-hash când se schimbă costul.
- Evenimente în jurnal: `LoginSucceeded`, `LoginFailed`, `LoginThrottled`, `Logout`,
  `FirstAdminCreated`, `UserCreated`, `PasswordChanged`, `UnauthorizedCall`.

Permisiuni: `CREATE ROLE licenta_app`, `GRANT EXECUTE ON SCHEMA::app TO licenta_app`. Nimic
altceva.

## Partea C#

Interfețele publice sunt în `Licenta.Core/Auth` și `Licenta.Core/App` și sunt deja scrise;
implementarea se face fără a le schimba semnătura.

- `IAuthService` — login, logout, primul Admin, creare cont, schimbarea parolei proprii.
- `ISessionContext` — utilizatorul curent și rolul lui. Token-ul de sesiune este ținut doar
  în memorie, în implementare, și nu este expus prin interfață.
- `IAppStateService` — starea bazei de date la pornire.
- Reguli pe client (clasele `UsernameRules`, `PasswordRules`): nume 3–50 de caractere din
  setul permis; parolă 10–128 de caractere, diferită de nume (fără a ține cont de majuscule).
  Baza de date nu vede parola, deci regula de parolă se poate aplica doar pe client.
- BCrypt rulează pe fir de fundal. Toate apelurile sunt asincrone și primesc
  `CancellationToken`.
- Erorile de conectare ajung la interfață ca `DataAccessException`; mesajul afișat este
  generic, detaliul merge doar în log.

## Ce nu acoperă proiectarea

- La instalare, înainte de crearea primului Admin, oricine are drept de EXECUTE îl poate crea
  el. Primul Admin se creează imediat după instalare.
- Un cont Windows care este administrator al SQL Server poate face orice în baza de date.
  Pe calculatorul de dezvoltare, acesta este chiar contul dezvoltatorului.
- Regula de parolă este aplicată de client; un client modificat își poate pune singur o parolă
  slabă pe propriul cont.

# Autentificare și sesiuni — proiectare și contract

Document de referință pentru Pasul 1, completat la Pasul 2. Partea SQL (`db/migrations/`) și partea C#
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
  stabil, ca să nu se poată afla ce conturi există. Este derivat din
  `SHA2_256(EnumerationSecret + 'fake-salt:' + UsernameKey)`; eticheta îl separă de cheia
  contorului de încercări, care folosește același secret.
- `proof` circulă doar pe conexiunea criptată (`Encrypt=True`) și nu se scrie în log.
- **`proof` și token-ul de sesiune nu apar în nicio interogare.** SQL Server reține valorile
  parametrilor în planurile de execuție (memoria de planuri și Query Store, care ajunge în
  fișierul bazei de date). De aceea fiecare procedură calculează întâi `SHA2_256` într-o
  variabilă locală și folosește mai departe doar variabila; parametrii secreți nu sunt dați
  niciunei funcții și nu apar în niciun `SELECT`, `INSERT` sau `UPDATE`. Un test caută o
  dovadă și un token cunoscute în Query Store și în memoria de planuri. În plus,
  `db/setup.ps1` oprește Query Store pe baza de date.

## Limitarea încercărilor

- Contorul se ține în `dbo.LoginThrottle`, **pe numele tastat** (normalizat), indiferent dacă
  există contul. Un cont real și unul inexistent se comportă identic.
- Numele tastat nu se păstrează: cheia contorului este
  `SHA2_256(EnumerationSecret + UsernameKey)`. Un utilizator care își scrie din greșeală
  parola în câmpul de nume nu o lasă astfel în baza de date.
- **Încercarea se numără la `usp_Auth_Begin`, înainte de verificare.** Astfel cererile
  trimise în paralel nu pot depăși limita.
- Se acordă cel mult `MaxFailedAttempts` (5) verificări. Următoarea cerere pune pauza.
- Pauza: `BaseLockoutSeconds` (60) × 2^nivel, cel mult `MaxLockoutSeconds` (900). Nivelul
  crește la fiecare pauză.
- După `FailureWindowSeconds` (900) fără încercări, contorul și nivelul se șterg.
- Un login reușit șterge contorul și nivelul.
- Nu există blocare definitivă, dar vezi „Ce nu acoperă proiectarea”: cine tot repetă
  încercările poate ține un cont în pauză.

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
| `dbo.AuthSettings` | Un singur rând (`SettingsId` = 1): `MaxFailedAttempts` 5, `BaseLockoutSeconds` 60, `MaxLockoutSeconds` 900, `FailureWindowSeconds` 900, `AttemptLifetimeSeconds` 120, `SessionIdleMinutes` 60, `SessionAbsoluteHours` 12, `BcryptWorkFactor` 12 (permis 10–16), `AuditRetentionDays` 365, `EnumerationSecret` binary(32) generat aleatoriu la instalare |
| `dbo.Users` | `UserId` (identity, PK), `Username` nvarchar(50), `UsernameKey` varchar(50) (majuscule, colaționare binară, unic), `PasswordSalt` varchar(29), `PasswordVerifier` binary(32), `Role` varchar(20) cu CHECK (`Admin`, `Operator`), `IsActive` bit, `CreatedAt`, `CreatedByUserId`, `PasswordChangedAt`, `LastLoginAt` |
| `dbo.LoginThrottle` | `ThrottleKey` binary(32) (PK), `FailedCount`, `LockoutLevel`, `LastAttemptAt`, `LockoutEnd` |
| `dbo.AuthAttempts` | `AttemptId` uniqueidentifier (PK), `ThrottleKey` binary(32), `UserId` (nul pentru nume inexistent), `CreatedAt`, `ConsumedAt` |
| `dbo.Sessions` | `SessionId` (PK), `TokenHash` binary(32) unic = `SHA2_256(token)`, `UserId`, `CreatedAt`, `LastSeenAt`, `ExpiresAt`, `RevokedAt`, `Machine` |
| `dbo.AuthAudit` | `AuditId` bigint (PK), `OccurredAt`, `EventType` varchar(30), `UsernameKey` (doar pentru conturi existente), `UserId`, `ActorUserId`, `Machine`, `DbLogin` (implicit `ORIGINAL_LOGIN()`) |

Toate momentele sunt UTC (`SYSUTCDATETIME()`).

Reguli de validare, aplicate în proceduri:

- **Nume de utilizator:** după eliminarea spațiilor (doar caracterul spațiu) de la capete, 3–50 de caractere, doar
  `A-Z a-z 0-9 . _ -` (comparație binară, ca literele cu diacritice să nu treacă drept litere
  simple). Parametrul este `nvarchar(100)` tocmai ca un nume prea lung să fie respins, nu
  tăiat. `UsernameKey` = numele cu majuscule.
- **Salt:** exact 29 de caractere: `$2a$`, `$2b$` sau `$2y$`, două cifre de cost, `$`, apoi 22
  de caractere din alfabetul BCrypt (`./A-Za-z0-9`). Costul este între 10 și 16. Pentru o
  parolă nouă, costul trebuie să fie **exact** `BcryptWorkFactor`. Limita de sus contează: un
  salt cu cost uriaș ar ține ocupat procesorul oricărui client care încearcă acel nume.
  Clientul refuză, la rândul lui, orice salt primit cu cost în afara 10–16.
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
| `usp_Users_SetOwnPassword` | `@SessionToken` binary(32), `@CurrentProof` varchar(100), `@NewSalt` varchar(29), `@NewProof` varchar(100) | `Status` tinyint: 0 schimbată, 1 neautorizat, 2 parola curentă greșită, 3 date invalide, 4 în pauză; `RetryAfterSeconds` int (completat cu 4, și cu 2 dacă această greșeală a pus pauza) |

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
- Ordinea verificărilor: întâi autorizarea („neautorizat”, „există deja utilizatori”), apoi
  validitatea datelor.
- `usp_Users_CreateFirstAdmin` reușește doar dacă tabela `Users` este goală; verificarea și
  inserarea sunt în aceeași tranzacție, cu blocare, ca două apeluri simultane să nu creeze doi
  administratori. Când există deja utilizatori, răspunde fără să blocheze tabela.
- `usp_Users_Create` cere o sesiune validă cu rolul `Admin`. Un apel neautorizat se scrie în
  jurnal.
- `usp_Users_SetOwnPassword` cere sesiune validă **și** `proof`-ul parolei curente; un token
  furat nu ajunge pentru schimbarea parolei. O parolă curentă greșită se numără la contorul de
  încercări al acelui utilizator; în timpul pauzei răspunsul este 4, nu „parolă greșită”. După
  schimbare, celelalte sesiuni ale utilizatorului sunt revocate, iar sesiunea apelantului
  rămâne validă. Folosită și pentru re-hash când se schimbă costul.
- Contorul se șterge după `FailureWindowSeconds` fără încercări, socotite de la ultima
  încercare sau de la sfârșitul pauzei, oricare este mai târziu.
- Evenimente în jurnal: `LoginSucceeded`, `LoginFailed`, `LoginThrottled`, `Logout`,
  `FirstAdminCreated`, `UserCreated`, `PasswordChanged`, `UnauthorizedCall`.
- **Jurnalul primește rânduri doar pentru evenimente legate de un cont existent sau de o
  sesiune validă.** Nu se scrie nimic pentru: o încercare necunoscută sau expirată, un apel
  fără sesiune validă, `usp_Users_CreateFirstAdmin` după inițializare, încercări pe nume
  inexistente, apeluri respinse în timpul pauzei. Altfel oricine poate apela procedurile ar
  putea umple baza de date. `LoginThrottled` se scrie o dată per pauză, iar `UnauthorizedCall`
  cel mult o dată pe minut per utilizator.
- Rândurile din jurnal mai vechi de `AuditRetentionDays` (permis 30–3650) se șterg la
  curățenia oportunistă. Limita de un `UnauthorizedCall` pe minut este aproximativă: câteva
  apeluri perfect simultane pot scrie câte un rând fiecare.
- `Machine` este o valoare trimisă de client și nu poate fi considerată de încredere; doar
  `DbLogin` este stabilit de server.

Permisiuni: `CREATE ROLE licenta_app`, `GRANT EXECUTE ON SCHEMA::app TO licenta_app`. Nimic
altceva.

## Administrarea utilizatorilor și preferințe (Pasul 2)

Migrarea `db/migrations/002_users_admin.sql`. Regulile de mai sus rămân neschimbate: parametri
copiați în variabile locale, secrete doar ca hash, fără SQL dinamic, rolul citit din sesiune.

Modificări de schemă:

- `CK_AuthAudit_EventType` primește în plus `UserDeactivated`, `UserActivated`,
  `PasswordReset`, `UserUnlocked`.
- Tabel nou `dbo.UserPreferences`: `UserId` (PK, FK către `Users`), `Language` varchar(5)
  (`en` sau `ro`), `Theme` varchar(10) (`Light` sau `Dark`), `UpdatedAt`. Cel mult un rând per
  utilizator, deci creșterea este limitată de numărul de conturi.
- `IX_Sessions_UserId` este recreat fără coloana inclusă `RevokedAt` (vezi „Ordinea
  blocărilor”).
- **Procedurile din migrarea 001 sunt recreate în 002**, cu aceleași semnături și rezultate.
  Textul lor curent este deci cel din `002_users_admin.sql`. Toate primesc protecția descrisă
  la „Nicio procedură într-o tranzacție a apelantului”; în plus, `usp_Session_Get` nu mai
  citește și modifică rândul sesiunii în aceeași instrucțiune, iar `usp_Users_Create` verifică
  din nou apelantul sub blocare.

Procedură ajutătoare `internal.usp_Session_RequireAdmin` (`@TokenHash`, `@Now`, ieșiri
`@ActorId`, `@ActorKey`): întoarce utilizatorul sesiunii doar dacă sesiunea este validă și are
rolul `Admin`; atunci actualizează și `LastSeenAt`. Pentru o sesiune validă fără rol de Admin
scrie `UnauthorizedCall` (cel mult o dată pe minut per utilizator), la fel ca
`usp_Users_Create`. Primește hash-ul token-ului, niciodată token-ul.

Proceduri noi în schema `app`:

| Procedură | Parametri | Rezultat |
|---|---|---|
| `usp_Users_List` | `@SessionToken` binary(32) | Primul set: un rând cu `Status` tinyint (0 reușit, 1 neautorizat). Doar pentru 0, al doilea set, ordonat după nume: `UserId` int, `Username` nvarchar(50), `Role` varchar(20), `IsActive` bit, `CreatedAt` datetime2(3), `LastLoginAt` datetime2(3) (poate fi nul), `PausedSeconds` int (secunde rămase din pauza de login; nul dacă nu este în pauză) |
| `usp_Users_SetActive` | `@SessionToken` binary(32), `@UserId` int, `@IsActive` bit | `Status` tinyint: 0 făcut, 1 neautorizat, 2 utilizator inexistent, 3 nu se aplică propriului cont, 4 date invalide |
| `usp_Users_ResetPassword` | `@SessionToken` binary(32), `@UserId` int, `@Salt` varchar(29), `@Proof` varchar(100) | `Status` tinyint: 0 făcut, 1 neautorizat, 2 utilizator inexistent, 3 nu se aplică propriului cont, 4 date invalide |
| `usp_Users_Unlock` | `@SessionToken` binary(32), `@UserId` int | `Status` tinyint: 0 făcut, 1 neautorizat, 2 utilizator inexistent, 3 nu se aplică propriului cont |
| `usp_Preferences_Get` | `@SessionToken` binary(32) | Un rând dacă sesiunea este validă: `Language` varchar(5), `Theme` varchar(10) (ambele nule dacă utilizatorul nu a salvat nimic); zero rânduri altfel |
| `usp_Preferences_Set` | `@SessionToken` binary(32), `@Language` varchar(5), `@Theme` varchar(10) | `Status` tinyint: 0 salvat, 1 neautorizat, 2 date invalide |

Detalii de comportament:

- Primele patru cer o sesiune validă cu rolul `Admin`; cele două de preferințe cer doar o
  sesiune validă și lucrează numai pe contul sesiunii.
- Ordinea verificărilor: autorizarea, apoi validitatea datelor, apoi „propriul cont”, apoi
  existența utilizatorului.
- **Un Admin nu își poate dezactiva contul, nu își poate reseta parola și nu își poate șterge
  contorul de încercări pe această cale.** Parola proprie se schimbă doar cu
  `usp_Users_SetOwnPassword`, care cere parola curentă și numără fiecare verificare: un token
  furat nu ajunge. Dacă deținătorul unui token de Admin și-ar putea debloca propriul cont, ar
  putea încerca parole la nesfârșit. Regula garantează și că rămâne mereu cel puțin un Admin
  activ.
- `usp_Users_SetActive`, `usp_Users_ResetPassword`, `usp_Users_Unlock` și `usp_Users_Create`
  verifică din nou, în tranzacție și sub blocare, că apelantul mai este un Admin activ. Altfel
  doi administratori care se dezactivează unul pe altul în același moment ar putea reuși
  amândoi.
- **Ordinea blocărilor:** rândul din `LoginThrottle` al contului țintă (ca la login), apoi
  rândurile din `Users` ale apelantului și ale țintei, în ordinea crescătoare a `UserId`, doar
  cu blocări de actualizare, apoi `Sessions`, și abia la sfârșit modificarea din `Users`.
  Rândul din `Users` se modifică ultimul fiindcă `usp_Session_Get` și `usp_Auth_Logout` țin
  blocat un rând din `Sessions` cât citesc rândul din `Users`. Din același motiv indexul
  `IX_Sessions_UserId` nu mai include `RevokedAt`: altfel o deconectare ar bloca cele două
  indexuri în ordinea inversă față de revocarea tuturor sesiunilor unui cont. Un test rulează
  aceste apeluri simultan de zeci de ori și nu acceptă nicio interblocare. Pentru cazuri
  neprevăzute, clientul repetă o singură dată un apel ales de SQL Server ca victimă a unei
  interblocări (eroarea 1205), care este anulat complet de server.
- **Nicio procedură într-o tranzacție a apelantului.** Un membru al rolului `licenta_app` ar
  putea altfel deschide o tranzacție, apela o procedură și ține blocările ei oricât (de
  exemplu blocarea de interval pe `LoginThrottle` luată de `usp_Auth_Begin`), ceea ce ar opri
  toate autentificările. Fiecare procedură din `app` începe cu `SET IMPLICIT_TRANSACTIONS OFF`
  și refuză să ruleze când `@@TRANCOUNT > 0` (eroarea 50002). Clientul nu le apelează niciodată
  într-o tranzacție.
- `usp_Users_SetActive` cu valoarea pe care contul o are deja întoarce 0 și nu scrie nimic. La
  dezactivare, sesiunile contului sunt revocate, deci o reactivare nu le readuce la viață.
- `usp_Users_ResetPassword`: aceleași reguli de salt și dovadă ca la crearea contului. Revocă
  toate sesiunile contului țintă și îi șterge contorul de încercări. Merge și pentru un cont
  dezactivat.
- `usp_Users_Unlock` șterge contorul de încercări al numelui altui cont (pauza și nivelul).
  Scrie în jurnal doar dacă exista un contor.
- `usp_Users_List` întoarce toate conturile; pauza se calculează în interogare din
  `LoginThrottle`, fără ca `EnumerationSecret` să ajungă într-o variabilă sau la client.
- `usp_Preferences_Set` acceptă doar valorile enumerate mai sus (comparație binară).

Partea C#: `IUserAdminService` (`Licenta.Core/Users`) și `IUserPreferencesService`
(`Licenta.Core/Ui`). `IAuthService.CheckSessionAsync` întreabă serverul, prin
`usp_Session_Get`, dacă sesiunea mai este validă; interfața o apelează periodic, cât timp
aplicația nu este blocată, și scoate utilizatorul la ecranul de login când sesiunea a fost
revocată (cont dezactivat, parolă resetată) sau a expirat.

**Nu există blocare la inactivitate** (scoasă pe 2026-12-14, la cererea utilizatorului: cu
login-ul păstrat pe calculator, o repornire a aplicației o ocolea oricum). Cât fereastra este
deschisă, serverul este întrebat o dată pe minut, deci sesiunea nu expiră ca inactivă; se
încheie doar la durata totală (`SessionAbsoluteHours`), când login-ul păstrat deschide alta
pentru același cont, sau revocată (cont dezactivat, parolă resetată), când login-ul păstrat a
fost și el șters și utilizatorul ajunge la ecranul de login. Fereastra se blochează doar în
cazul de mai jos (sesiunea încheiată sub o lucrare care o ține în viață), iar atunci serverul
nu mai este întrebat nimic până la deblocare. `ISessionGuard.KeepSessionAlive` (acum doar o antrenare în curs) contează doar pentru ce se
întâmplă când sesiunea se încheie: rezultatul lucrării poate fi înregistrat doar cu o sesiune
validă, deci fereastra nu este părăsită (vezi mai jos). Un răspuns „sesiune încheiată” sosit în
timp ce o deblocare înlocuiește sesiunea este ignorat (poate fi despre sesiunea veche);
următoarea întrebare îl confirmă sau nu.

**Sesiunea se poate încheia și sub o astfel de lucrare** (a atins durata totală sau a fost
revocată). Regulile din bază nu se schimbă: sesiunea este încheiată și nimic nu mai trece cu
token-ul ei. Se schimbă doar ce face interfața: cât o lucrare ține `KeepSessionAlive`,
fereastra **se blochează** în loc să iasă la ecranul de login (ieșirea ar anula lucrarea), cu
mesajul că sesiunea s-a încheiat și că încheierea ei nu oprește lucrarea. Deblocarea este, ca
întotdeauna, un login nou cu parola. Lucrarea care a fost refuzată între timp așteaptă
deblocarea prin `ISessionGuard.RenewSessionAsync` și își repetă apelul cu sesiunea nouă
(`docs/antrenare.md`, „O antrenare nu este oprită de nicio limită de timp”). Cât fereastra
este în această stare, serverul nu mai este întrebat nimic. Fără nicio lucrare în curs,
comportamentul este cel dinainte: ieșire la ecranul de login.

Singurul apel către bază care nu cere sesiune, în afara celor de autentificare, este
`usp_TrainingRuns_Heartbeat`: reînnoiește lease-ul unei antrenări în curs și se autentifică
prin token-ul de lease al rulării (`docs/antrenare.md`).

Blocarea din interfață nu închide sesiunea de pe server. Deblocarea este un login nou cu
parola utilizatorului curent (aceleași limite de încercări), care înlocuiește sesiunea veche.

## Login păstrat pe calculator (migrarea 012)

Cerut de utilizator pe 2026-12-14: după ce cineva s-a autentificat o dată pe un calculator,
aplicația deschide acel cont singură la fiecare pornire, și după o repornire a calculatorului,
până la **Sign out** (din Settings). O sesiune nu poate face asta: expiră după
`SessionIdleMinutes` fără activitate și după `SessionAbsoluteHours` oricum, iar aplicația o
închide la ieșire.

**Ce se păstrează și unde.** La un login reușit (și după deblocarea ecranului sau schimbarea
propriei parole) aplicația cere un *token de login păstrat* (`usp_Remember_Create`, pentru
contul sesiunii valide). Token-ul are 32 de octeți aleatori generați de baza de date; în
`dbo.RememberedLogins` stă doar `SHA2_256` al lui. Aplicația îl scrie în
`station/remembered-login.bin` sub rădăcina de date, criptat cu DPAPI pentru contul Windows
(`ISecretProtector`); fișierul are cel mult 4 KB, iar unul care nu poate fi decriptat de contul
curent sau nu are exact 32 de octeți este șters. Un singur login păstrat pe calculator și cont
Windows: ultimul care s-a autentificat. Cel de dinainte este șters și pe server.

**La pornire.** Dacă baza este la zi, `StartupSignIn` cere o sesiune nouă din token
(`usp_Remember_Resume`), aplică limba și tema utilizatorului și deschide fereastra principală;
altfel apare ecranul de login. O bază care nu răspunde lasă fișierul în pace (se încearcă la
următoarea pornire). La fel, când sesiunea folosită expiră cât aplicația e deschisă, fereastra
cere singură o sesiune nouă din token înainte de a trimite utilizatorul la login.

**Când un login păstrat nu mai e valid** (`internal.tvf_ValidRememberedLogin`, decis de bază):

- contul este dezactivat;
- parola contului s-a schimbat după ce a fost creat (resetare de Admin, schimbare făcută de
  utilizator pe alt calculator sau re-hash-ul de după o schimbare a costului BCrypt);
  calculatorul care a schimbat parola cere imediat altul;
- nu a fost folosit 90 de zile; fiecare folosire mută fereastra.

Primele două sunt aplicate și prin ștergere: triggerul `dbo.trg_Users_EndRememberedLogins`
șterge toate login-urile păstrate ale unui cont la dezactivare sau la schimbarea parolei, deci
un cont dezactivat și apoi reactivat nu se mai deschide singur. Rolul nu este păstrat: sesiunea
nouă primește rolul curent al contului. **Sign out** șterge întâi fișierul, apoi rândul
(`usp_Remember_Forget`); un rând rămas pe server fără fișier nu poate fi folosit și dispare
după 90 de zile.

**Creștere.** Un rând se scrie doar pentru contul unei sesiuni valide și fiecare cont are cel
mult 10 (cel nou le șterge pe cele mai vechi și pe cele care nu mai pot fi valide). Un token
care nu se potrivește cu nimic nu scrie nimic. `usp_Remember_Resume` scrie doar pentru un rând
valid: `LastUsedAt`, o sesiune, `LastLoginAt` și un rând de audit `SessionResumed`.

**Ordinea blocărilor** (extinde 002): rândul `LoginThrottle` al contului, apoi rândul lui din
`dbo.Users` (blocare de actualizare), apoi `dbo.Sessions` și `dbo.RememberedLogins`, la sfârșit
schimbarea din `dbo.Users` (al cărei trigger șterge rânduri `RememberedLogins`) și auditul.
`usp_Remember_Forget` șterge un singur rând după token și nu blochează altceva.

**Ce se pierde.** Cine poate citi token-ul (adică poate rula cod sub contul Windows care s-a
autentificat, pe acel calculator) poate deschide contul de pe orice calculator care ajunge la
bază, până la Sign out, schimbarea parolei, dezactivare sau 90 de zile fără folosire. Nu există
blocare la inactivitate: pe un calculator folosit de mai mulți oameni, fiecare trebuie să dea
Sign out.

## Partea C#

Interfețele publice sunt în `Licenta.Core/Auth` și `Licenta.Core/App` și sunt deja scrise;
implementarea se face fără a le schimba semnătura.

- `IAuthService` — login, logout, primul Admin, creare cont, schimbarea parolei proprii.
- `ISessionContext` — utilizatorul curent și rolul lui. Token-ul de sesiune este ținut doar
  în memorie, în implementare, și nu este expus prin interfață.
- `IAppStateService` — starea bazei de date la pornire.
- Reguli pe client (clasele `UsernameRules`, `PasswordRules`): nume 3–50 de caractere din
  setul permis; parolă **oricare, nevidă**, cel mult 128 de caractere (cerut de utilizator pe
  2026-12-14: „să pot pune ce parolă vreau eu”; înainte: 10–128 de caractere, diferită de nume).
  Limita de sus ține doar intrarea BCrypt mărginită. Baza de date nu vede parola, deci regula
  de parolă se poate aplica doar pe client.
- BCrypt rulează pe fir de fundal. Toate apelurile sunt asincrone și primesc
  `CancellationToken`.
- Numele tastat nu se scrie în logul aplicației la un login eșuat sau în pauză (poate fi o
  parolă scrisă în câmpul greșit). Se loghează doar numele din baza de date, la succes.
- Conexiunea trebuie să fie criptată. `TrustServerCertificate=True` este acceptat doar când
  serverul este pe același calculator (`localhost`, `.`, `(local)`, `127.0.0.1`, `::1` sau
  numele calculatorului); pentru un server din rețea, certificatul trebuie să fie valid.
- Erorile de conectare ajung la interfață ca `DataAccessException`; mesajul afișat este
  generic, detaliul merge doar în log.

## Ce nu acoperă proiectarea

- **Un cont poate fi ținut în pauză.** Limita este pe nume, deci cine repetă încercările
  (de la ecranul de login sau apelând direct procedura) poate pune din nou pauza imediat ce
  expiră, iar utilizatorul real nu apucă să intre. Este prețul protecției împotriva ghicirii
  parolei. Ieșirea: un Admin deblochează contul din pagina Users (`usp_Users_Unlock`). Un
  Admin nu își poate debloca propriul cont (vezi mai sus): îl deblochează alt Admin sau, dacă
  nu există altul, administratorul bazei de date, cu `db/tools/unlock-user.sql`.
- **`proof` ține loc de parolă până la schimbarea ei.** Cine o interceptează o dată se poate
  autentifica. De aceea nu trebuie să ajungă nicăieri: conexiune criptată cu certificat
  verificat în rețea, nicio scriere în log, nicio apariție în interogări.
- **Limita este doar pe nume.** Încercarea câtorva parole comune pe toate conturile este
  limitată doar la aproximativ 5 încercări pe sfert de oră pentru fiecare cont.
- **Un utilizator autentificat poate genera multe rânduri** (login-uri repetate, de exemplu).
  Acestea îi sunt atribuite în jurnal, dar nu sunt limitate.
- **Saltul fals folosește costul curent.** După o schimbare a `BcryptWorkFactor`, conturile
  reale care nu s-au mai autentificat au încă saltul cu costul vechi și pot fi deosebite de
  numele inexistente. La fel, saltul întors pentru un nume se schimbă când contul este creat
  sau își schimbă parola.
- **Re-hash-ul de la login trece prin `usp_Users_SetOwnPassword`**, deci după o schimbare a
  costului, primul login al unui utilizator îi închide celelalte sesiuni.
- La instalare, înainte de crearea primului Admin, oricine are drept de EXECUTE îl poate crea
  el. Primul Admin se creează imediat după instalare.
- Un cont Windows care este administrator al SQL Server poate face orice în baza de date.
  Pe calculatorul de dezvoltare, acesta este chiar contul dezvoltatorului.
- Regula de parolă este aplicată de client și, de la 2026-12-14, la cererea utilizatorului,
  acceptă orice parolă nevidă: o parolă scurtă sau egală cu numele este alegerea celui care o
  pune. Limitarea încercărilor (pauzele după greșeli) rămâne singura apărare împotriva ghicirii.
- **Parola pusă de un Admin îi este cunoscută acelui Admin** (la crearea contului și la
  resetare). Nu există încă obligația de a o schimba la primul login; utilizatorul o poate
  schimba din Settings.
- Nu există blocare la inactivitate (scoasă pe 2026-12-14): o fereastră deschisă și
  nesupravegheată rămâne autentificată. Limitele reale sunt pe server: `SessionIdleMinutes`
  pentru o aplicație închisă sau blocată și `SessionAbsoluteHours`.

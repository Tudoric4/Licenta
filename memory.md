# memory.md — starea proiectului

Fișierul acesta spune unde am ajuns. Se actualizează la finalul fiecărui pas.
Ultima actualizare: 2026-11-29, la finalul Pasului 0 (completat cu planul detaliat și uneltele).

## Unde suntem

**Pasul 1 este în lucru**, pe branch-ul `pas-1-autentificare`. Contractul este scris
(`docs/auth.md`, interfețele din `Licenta.Core`); implementarea este împărțită în trei:
scripturile SQL (`db/`), serviciile și testele (`Licenta.Core`, `Licenta.Tests`), ferestrele
(`Licenta/`).

| Pas | Conținut | Stare |
|---|---|---|
| 0 | Fundație: structură, `CLAUDE.md`, `memory.md`, skill, diagramă, review cod existent | gata |
| 1 | Bază de date nouă, autentificare, roluri Admin/Operator, repararea login-ului | în lucru |
| 2 | Scheletul interfeței: WPF-UI, MVVM, navigare pe roluri, limbă en/ro, pagina Users | neînceput |
| 3 | Serverul Python (FastAPI), pornit automat din aplicație, GPU, contractul API | neînceput |
| 4 | Proiecte, import poze OK, unealta Brush, dataset 512×512 | neînceput |
| 5 | Modulul de evaluare a datasetului | neînceput |
| 6 | Antrenarea inițială, model Champion v1 | neînceput |
| 7 | Inspecție din folder sau cameră live, verdict + overlay, istoric | neînceput |
| 8 | Feedback operator, coadă, prag N, Challenger vs. Champion, promovare | neînceput |
| 9 | Teste cap-coadă, ghid de instalare, documentație pentru licență | neînceput |

## Ce s-a făcut la Pasul 0

- Branch `pas-0-fundatie`, pornit din `master` (commit `343de15`), adus apoi în `master`.
- Reguli și orientare: `CLAUDE.md`, `memory.md`, `README.md`, skill-urile `harta-proiect`
  (unde este fiecare fișier) și `pas` (cum se execută un pas).
- `docs/plan.md`: specificația detaliată a pașilor 1–9 și deciziile de arhitectură.
- `docs/flux-aplicatie.md`: schema în Mermaid, cu nodurile noi 0.5 și 1.4.
- `tools/test-sql.sh` și `tools/check-mermaid/`: unelte de verificare pentru mediul cloud.
- Folderele `ml/` și `db/`; `.gitignore` completat (configurare locală, Python, date, modele).
- Codul aplicației **nu a fost modificat** la acest pas.

Verificat în mediul cloud:
- Proiectul existent se compilează pe Linux cu `EnableWindowsTargeting=true`: 0 erori,
  0 avertismente (.NET SDK 10.0.115, instalat cu `apt`).
- Pachetele NuGet nu au vulnerabilități cunoscute. Există versiuni mai noi:
  `Microsoft.Data.SqlClient` 8.0.0 (acum 7.1.1); pentru `BCrypt.Net-Next` review-ul a
  semnalat 4.2.1 (acum 4.2.0), neverificat direct.
- SQL Server 2022 Express pornește în container prin `tools/test-sql.sh` și răspunde la
  interogări. Se va folosi pentru testele de integrare de la Pasul 1.
- Diagrama Mermaid se randează corect. Prima variantă avea titlurile zonelor stricate
  („0. …” era citit ca listă); a fost corectată, iar `tools/check-mermaid` prinde acum
  această greșeală.

Neverificat (nu se poate în cloud): pornirea aplicației, login-ul pe SQL Server-ul de pe
calculatorul utilizatorului.

## Review-ul codului existent (login)

Făcut de două ori, independent: o dată de sesiunea principală, o dată de un subagent Opus.
Constatările de mai jos au fost confirmate prin citirea codului, cu excepția celor marcate.
Se repară toate la Pasul 1.

Probleme de securitate:
1. **Baza de date poate fi modificată pe lângă aplicație.** Conexiunea folosește contul
   Windows (`AuthService.cs:14-16`), deci orice utilizator cu drept pe tabela `Users` își
   poate schimba singur rolul din SSMS. Soluție: drepturi doar de EXECUTE pe proceduri
   stocate, fără acces direct la tabele.
2. **Se poate afla ce conturi există.** Un cont inexistent nu se blochează niciodată, unul
   real da; în plus, pentru un cont blocat răspunsul vine mai repede, fără BCrypt
   (`AuthService.cs:55-56`).
3. **Limita de 5 încercări poate fi ocolită** cu cereri în paralel: citirea și actualizarea
   sunt pași separați, fără tranzacție (`AuthService.cs:36` și `62-73`).
4. **Mesajul de eroare brut ajunge la utilizator** (`LoginWindow.xaml.cs:49`): poate conține
   numele serverului și al contului Windows.
5. **Oricine poate ține blocat contul de Admin** cu 5 parole greșite la fiecare 15 minute.
   Decizie de proiectare, de rezolvat cu deblocare de către alt Admin sau întârzieri
   progresive.

Probleme de funcționare:
6. **Rolul se pierde după login** (`LoginWindow.xaml.cs:35`): `MainWindow` nu știe cine s-a
   autentificat, deci nu poate aplica Admin / Operator.
7. **Rolul implicit la crearea unui cont este `User`** (`AuthService.cs:89`), care nu există
   în schemă.
8. **Verificarea parolei blochează interfața** câteva zecimi de secundă: BCrypt rulează pe
   firul de interfață (`AuthService.cs:44`, `58`). Durata exactă trebuie măsurată pe Windows.
9. **Numele de utilizator peste 50 de caractere este tăiat în tăcere**, iar după login se
   reține numele tastat, nu cel din baza de date (`AuthService.cs:39`, `86`).
10. **Încercările greșite vechi nu expiră**: 4 greșeli luna trecută plus una azi blochează
    contul.
11. *(De verificat pe Windows)* Un hash creat altfel decât prin `EnhancedHashPassword`
    (de exemplu cu un generator online) nu va trece niciodată verificarea.

Ce lipsește:
- Scriptul SQL al tabelei `Users` și un mod de a crea primul Admin.
- Verificarea rolului în servicii; crearea de conturi permisă doar unui Admin.
- Politică de parolă, jurnal de autentificări, logout și blocare la inactivitate.
- Tratarea globală a excepțiilor cu scriere în log.
- Connection string-ul este scris direct în cod.

Tabela `Users` dedusă din interogări: `UserId` (int, identity), `Username` (nvarchar 50,
unic), `PasswordHash` (nvarchar 100), `Role` (nvarchar 20), `IsActive` (bit, implicit 1),
`FailedAttempts` (int, implicit 0), `LockoutEnd` (datetime2, nul), `LastLoginAt` (datetime2,
nul). Tipurile coloanelor de dată sunt presupuneri.

## Decizii luate

| Decizie | Motiv |
|---|---|
| Se păstrează proiectul și numele `Licenta`; se adaugă `ml/`, `db/`, `docs/` | Există deja cod funcțional în repo |
| .NET 10, WPF + WPF-UI, MVVM | Interfața trebuie să fie .NET; .NET 10 este versiunea deja folosită |
| `Licenta.Core` fără WPF, cu servicii și view-model-uri | Doar codul fără WPF poate fi testat pe Linux |
| `SqlClient` + proceduri stocate, fără ORM | Aplicația primește doar EXECUTE, fără drepturi pe tabele |
| Migrări SQL numerotate, câte tabele cere fiecare pas | Nu se proiectează tabele pentru funcții care încă nu există |
| Bază de date nouă, creată din scripturi | Scriptul vechi al tabelei `Users` s-a pierdut |
| Server ML în Python (FastAPI) pe `127.0.0.1` | Modelele din schemă există doar în ecosistemul Python |
| Fiecare produs / linie este un „proiect” separat | Aplicația trebuie să fie generală |
| Engleză implicit, română din setări | Cerința utilizatorului |
| Modele mici, antrenate pe rând, precizie mixtă | GPU țintă: RTX 4060 de laptop |
| Set fix de test izolat și meta-model pe predicții out-of-fold | Altfel acuratețea măsurată iese fals de mare |
| Un branch per pas, apoi `master` adus la zi și push, fără a întreba | Utilizatorul vrea ca rezultatul să apară direct în repo |
| Cod și comentarii noi în engleză | Decizia sesiunii, se poate schimba la cerere |

## Cerințe ale utilizatorului de ținut minte

- Se lucrează pe pași. „Fă pasul N” pornește pasul N; la final se așteaptă o cerere nouă.
- Commit și push automat la finalul fiecărei etape, inclusiv în `master`; utilizatorul nu
  vrea să facă nimic manual în git.
- Codul trebuie să fie foarte bine optimizat și foarte sigur (regulile sunt în `CLAUDE.md`).
- Ținta de acuratețe este peste 99% dacă este posibil; nu se poate garanta dinainte.
- Modulul de evaluare a datasetului (Pasul 5) verifică numărul și calitatea pozelor și
  blochează antrenarea când datele sunt insuficiente.
- **Baza de date de pe calculatorul utilizatorului:** pe 2026-11-29 a autorizat ștergerea și
  recrearea `LicentaDb` (conținea doar tabela `Users`). Autorizarea acoperă doar Pasul 1.
  După ce baza conține date reale, nu se mai șterge fără o confirmare nouă.
- Calculatorul utilizatorului: Windows 11, RTX 4060 de laptop, SQL Server Express
  (`localhost\SQLEXPRESS`).

## Întrebări deschise pentru utilizator

- Cele două conversații din claude.ai menționate de utilizator nu pot fi citite din sesiunea
  de cod; dacă au decizii importante, trebuie lipite aici.
- Accesul la calculatorul utilizatorului (pentru interfață, GPU, SQL Server-ul lui) nu este
  încă rezolvat: folderul proiectului nu este oferit sesiunilor cloud prin Remote Control.
  Varianta sigură este o sesiune pornită direct pe calculatorul lui, în folderul repo-ului.

## Ce urmează: Pasul 1

Specificația completă este în `docs/plan.md`, secțiunea „Pasul 1”. Pe scurt: bază de date
nouă din scripturi, autentificare rescrisă peste proceduri stocate, roluri, primul Admin,
teste de integrare pe SQL Server din container, repararea celor 11 probleme de mai sus.

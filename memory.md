# memory.md — starea proiectului

Fișierul acesta spune unde am ajuns. Se actualizează la finalul fiecărui pas.
Ultima actualizare: 2026-11-29, la finalul Pasului 0.

## Unde suntem

**Pasul 0 este terminat. Urmează Pasul 1, care nu a fost început** — se așteaptă acordul
utilizatorului.

| Pas | Conținut | Stare |
|---|---|---|
| 0 | Fundație: structură, `CLAUDE.md`, `memory.md`, skill, diagramă, review cod existent | gata |
| 1 | Bază de date, roluri Admin/Operator, repararea login-ului (lista de mai jos) | neînceput |
| 2 | Scheletul interfeței: WPF-UI, MVVM, navigare, dashboard pe roluri, limbă en/ro | neînceput |
| 3 | Serverul Python (FastAPI), pornit automat din aplicație, încărcare GPU | neînceput |
| 4 | Proiecte, import poze OK, unealta Brush, dataset 512×512 | neînceput |
| 5 | Modulul de evaluare a datasetului | neînceput |
| 6 | Antrenarea inițială, model Champion v1 | neînceput |
| 7 | Inspecție din folder sau cameră live, verdict + overlay, istoric | neînceput |
| 8 | Feedback operator, coadă, prag N, Challenger vs. Champion, promovare | neînceput |
| 9 | Teste cap-coadă, ghid de instalare, documentație pentru licență | neînceput |

## Ce s-a făcut la Pasul 0

- Branch `pas-0-fundatie`, pornit din `master` (commit `343de15`).
- Adăugate: `CLAUDE.md`, `memory.md`, `README.md`, `docs/flux-aplicatie.md` (schema în
  Mermaid), skill-ul `.claude/skills/harta-proiect`, folderele `ml/` și `db/`.
- `.gitignore` completat: configurare locală, mediu Python, date și ponderi de modele.
- Codul aplicației **nu a fost modificat** la acest pas.

Verificat în mediul cloud:
- Proiectul existent se compilează pe Linux cu `EnableWindowsTargeting=true`: 0 erori,
  0 avertismente (.NET SDK 10.0.115).
- Pachetele NuGet nu au vulnerabilități cunoscute. Există versiuni mai noi:
  `Microsoft.Data.SqlClient` 8.0.0 (acum 7.1.1); pentru `BCrypt.Net-Next` review-ul a
  semnalat 4.2.1 (acum 4.2.0), neverificat direct.

Neverificat (nu se poate aici): pornirea aplicației, login-ul pe SQL Server real. Diagrama
Mermaid nu a fost testată la randare; se verifică vizual pe GitHub.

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
| Server ML în Python (FastAPI) pe `127.0.0.1` | Modelele din schemă există doar în ecosistemul Python |
| Fiecare produs / linie este un „proiect” separat | Aplicația trebuie să fie generală |
| Engleză implicit, română din setări | Cerința utilizatorului |
| Modele mici, antrenate pe rând, precizie mixtă | GPU țintă: RTX 4060 de laptop |
| Set fix de test izolat și meta-model pe predicții out-of-fold | Altfel acuratețea măsurată iese fals de mare |
| Un branch per pas, fără pull request | `master` rămâne curat până verifică utilizatorul |
| Cod și comentarii noi în engleză | Decizia sesiunii, se poate schimba la cerere |

## Cerințe ale utilizatorului de ținut minte

- Se lucrează pe pași; nu se trece la pasul următor fără acord.
- Codul trebuie să fie foarte bine optimizat și foarte sigur (regulile sunt în `CLAUDE.md`).
- Ținta de acuratețe este peste 99% dacă este posibil; nu se poate garanta dinainte.
- Modulul de evaluare a datasetului (Pasul 5) verifică numărul și calitatea pozelor și
  blochează antrenarea când datele sunt insuficiente. Praguri de pornire propuse,
  configurabile per proiect: minim 100 poze OK, minim 30 pe fiecare tip de defect, minim 300
  în setul de test.

## Întrebări deschise pentru utilizator

- Scriptul de creare al tabelei `Users` din SSMS (altfel se folosește varianta dedusă).
- Cum a fost creat primul cont și cu ce rol.
- Cele două conversații din claude.ai menționate de utilizator nu pot fi citite din sesiunea
  de cod; dacă au decizii importante, trebuie lipite aici.

## Ce urmează: Pasul 1

1. `db/`: scripturi SQL versionate pentru `Users` și restul tabelelor (proiecte, tipuri de
   defecte, imagini, modele, inspecții, feedback, antrenări), cu proceduri stocate și
   drepturi minime.
2. Repararea celor 11 probleme de mai sus în `AuthService` și `LoginWindow`.
3. Roluri Admin / Operator și sesiunea utilizatorului autentificat.
4. Connection string în configurare, creare primul Admin, jurnal de autentificări.
5. Teste automate pentru logica de autentificare.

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
| `Licenta.slnx` | Soluția .NET (un singur proiect deocamdată) |
| `Licenta/` | Aplicația WPF, .NET 10 (`net10.0-windows`) |
| `ml/` | Serverul Python de ML — gol până la Pasul 3 |
| `db/` | Scripturile SQL Server — gol până la Pasul 1 |
| `docs/flux-aplicatie.md` | Schema completă a aplicației (Mermaid) |
| `docs/plan.md` | Specificația fiecărui pas și deciziile de arhitectură |
| `tools/test-sql.sh` | Pornește SQL Server Express de test în container (doar în cloud) |
| `tools/check-mermaid/` | Verifică randarea diagramelor Mermaid dintr-un fișier Markdown |
| `.claude/skills/pas/` | Protocolul de executare a unui pas („fă pasul N”) |
| `CLAUDE.md` | Reguli de lucru, securitate, performanță, comenzi |
| `memory.md` | La ce pas suntem, decizii, probleme cunoscute |
| `README.md` | Prezentarea proiectului |

## Aplicația WPF (`Licenta/`)

| Fișier | Rol |
|---|---|
| `Licenta.csproj` | Ținta .NET și pachetele NuGet (`BCrypt.Net-Next`, `Microsoft.Data.SqlClient`) |
| `App.xaml`, `App.xaml.cs` | Pornirea aplicației; fereastra de start este `LoginWindow` |
| `LoginWindow.xaml` | Formularul de login: `txtUser`, `txtPass`, `lblEroare`, `btnLogin` |
| `LoginWindow.xaml.cs` | Click pe login, afișarea erorilor, deschiderea `MainWindow` |
| `MainWindow.xaml`, `.xaml.cs` | Fereastra principală, goală deocamdată |
| `Services/AuthService.cs` | Login, blocare după încercări greșite, creare cont, connection string |
| `AssemblyInfo.cs` | Generat de șablon, nu se modifică |

Baza de date: `LicentaDb` pe `localhost\SQLEXPRESS`, autentificare Windows. Singura tabelă
folosită acum este `dbo.Users`; scriptul ei nu este încă în repo.

## Vreau să schimb… → merg la…

| Cerință | Fișier |
|---|---|
| Regulile de login (număr de încercări, durata blocării, costul BCrypt) | `Licenta/Services/AuthService.cs`, constantele de la început |
| Interogările pe `Users` | `Licenta/Services/AuthService.cs` |
| Connection string-ul | `Licenta/Services/AuthService.cs` (se mută în configurare la Pasul 1) |
| Aspectul sau textele ferestrei de login | `Licenta/LoginWindow.xaml` (texte) și `LoginWindow.xaml.cs` (mesaje de eroare) |
| Ce se întâmplă după un login reușit | `Licenta/LoginWindow.xaml.cs`, metoda `btnLogin_Click` |
| Fereastra cu care pornește aplicația | `Licenta/App.xaml`, atributul `StartupUri` |
| Un pachet NuGet | `Licenta/Licenta.csproj` |
| Ce fișiere nu ajung în repo | `.gitignore`, secțiunea „Proiect Licenta” de la final |
| Schema aplicației | `docs/flux-aplicatie.md`, apoi `node tools/check-mermaid/check.js docs/flux-aplicatie.md` |
| Ce conține un pas sau o decizie de arhitectură | `docs/plan.md` |
| Cum se execută un pas (ordinea verificărilor, commit, push) | `.claude/skills/pas/SKILL.md` |
| Regulile de lucru, securitate, performanță | `CLAUDE.md` |

## Unde vor sta lucrurile care încă nu există

Orientativ, ca fișierele noi să ajungă de la început la locul lor; detaliile sunt în
`docs/plan.md`. Se înlocuiește cu căile reale pe măsură ce apar.

| Zonă | Loc planificat | Pas |
|---|---|---|
| Migrări SQL, proceduri stocate, script de instalare | `db/migrations/`, `db/setup.ps1` | 1 |
| Servicii, acces la date, sesiune (fără WPF) | `Licenta.Core/` | 1 |
| Teste .NET | `Licenta.Tests/` | de la 1 |
| Configurarea aplicației | `Licenta/appsettings.json` | 1 |
| Pagini și resurse de limbă | `Licenta/Views/`, `Licenta/Resources/` | 2 |
| View-model-uri | `Licenta.Core/ViewModels/` | 2 |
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

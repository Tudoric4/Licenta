---
name: pas
description: Execută un pas din planul proiectului Licenta, de la început până la commit și push. Folosește-l când utilizatorul scrie „/pas N”, „fă pasul N”, „începe pasul N”, „continuă cu pasul următor” sau cere reluarea unui pas neterminat. Conține protocolul complet, ca o conversație nouă să știe exact ce are de făcut.
---

# Executarea unui pas

Argument: numărul pasului (0–10). Fără argument, pasul este primul „neînceput” sau „în lucru”
din `memory.md`.

Cererea utilizatorului de a face pasul N este acordul explicit pentru pasul N și doar pentru
el. La final te oprești; nu începi pasul N+1.

## 1. Orientare

1. Citește `memory.md`. Verifică starea pasului cerut:
   - „gata” → spune-i utilizatorului că e făcut și întreabă ce vrea schimbat.
   - un pas anterior nu e „gata” → spune-i și întreabă dacă îl faci întâi pe acela.
   - „în lucru” → reia de unde scrie în `memory.md`, pe branch-ul existent.
2. Citește secțiunea pasului din `docs/plan.md` și partea „Decizii care se aplică la toți
   pașii”.
3. Deschide skill-ul `harta-proiect` pentru locul fișierelor. Citește doar fișierele pe care
   urmează să le modifici.
4. Uită-te în `memory.md` la „Întrebări deschise”. Dacă una blochează pasul, pune-o acum.

## 2. Pregătire

1. Adu `master` la zi și creează branch-ul `pas-N-nume-scurt` din el.
2. Marchează pasul „în lucru” în `memory.md`.
3. În mediul cloud: dacă pasul atinge SQL, pornește serverul de test cu
   `tools/test-sql.sh start`.

## 3. Lucru

1. Proiectează întâi: interfețe, contracte, scheme. Abia apoi împarte implementarea.
2. Împarte munca după tabelul din `docs/plan.md` („Cum se împarte munca între modele”).
   Fiecare subagent primește: scopul, fișierele lui, contractul de respectat, regulile din
   `CLAUDE.md` și ce înseamnă „gata”. Doi subagenți nu scriu în același fișier.
3. Integrează și citește tu tot ce au produs subagenții. Raportul unui subagent nu ține loc
   de verificare.

## 4. Verificare

În această ordine; nu treci mai departe cu o verificare picată:

1. Build fără erori și fără avertismente.
2. Toate testele, inclusiv cele pe SQL Server din container, dacă pasul atinge baza de date.
3. Dependențe fără vulnerabilități cunoscute.
4. Dacă s-a modificat o diagramă: `tools/check-mermaid`.
5. Review independent cu un subagent Opus care primește codul nou, nu concluziile tale.
   Verifici fiecare constatare în cod; pe cele reale le repari și rulezi din nou 1–3.
6. Treci prin „Gata când” din plan, punct cu punct.

Ce nu poate fi verificat în mediul curent se notează ca atare. Nu se declară verificat ceva
ce a fost doar compilat.

## 5. Închidere

1. `memory.md`: starea pasului, ce s-a făcut, ce s-a verificat și unde, ce a rămas de
   verificat pe Windows cu comenzile exacte, deciziile noi, întrebările deschise.
2. `harta-proiect`: fișierele noi, mutate, șterse; rândurile „vreau să schimb… → merg la…”.
3. `docs/plan.md`: doar dacă s-a deviat de la plan.
4. Commit pe branch-ul pasului și push. Apoi branch-ul se aduce în `master`: fast-forward
   dacă se poate; dacă `master` a avansat între timp pe GitHub (de exemplu utilizatorul a
   făcut merge la un pull request), se ia întâi `master` de pe GitHub și se face un merge
   obișnuit. Apoi push pentru `master`. Utilizatorul a cerut ca rezultatul să apară direct în
   repo, fără să facă el merge. Niciodată push forțat; la conflicte reale te oprești și îi
   spui.
5. Dacă pasul a adăugat o migrare și sesiunea rulează pe calculatorul utilizatorului: adu
   `LicentaDb` la zi (cerut de utilizator pe 2026-12-05, fără a mai întreba). Citești versiunea
   și numărul de rânduri din tabelele principale, faci o copie de siguranță `COPY_ONLY` în
   folderul implicit de backup al instanței (`LicentaDb_schemaN_AAAALLZZ.bak`, verificată cu
   `RESTORE VERIFYONLY`), rulezi `.\db\setup.ps1` **fără `-Reset`**, apoi verifici versiunea
   nouă și că numărul de rânduri este același. Notezi în `memory.md`, la „Baza reală”. Niciodată
   `-Reset` și nicio altă schimbare în `LicentaDb` fără o confirmare nouă. În mediul cloud
   treci în raport că utilizatorul are de rulat `.\db\setup.ps1`.
6. Raport în română: ce s-a făcut, ce e verificat și ce nu, ce are de rulat pe Windows,
   întrebări. Fără să începi pasul următor.

## Dacă pasul nu poate fi terminat

Împinge ce este stabil pe branch-ul pasului, **fără** a aduce `master` la zi, lasă pasul „în
lucru” în `memory.md` cu descrierea exactă a punctului în care ai rămas și spune-i
utilizatorului ce blochează.

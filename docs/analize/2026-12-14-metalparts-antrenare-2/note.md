# MetalParts — a doua antrenare reală (2026-12-13 → 14): date pentru analiza „ce putem îmbunătăți”

Acest fișier **nu este o analiză**, ci materialul pentru ea: tot ce s-a putut aduna despre
rularea 2, comparat cu rularea 1, plus întrebările la care analiza ar trebui să răspundă.
Nimic din aplicație sau din `LicentaDb` nu a fost modificat pentru a-l scrie (doar citire).

Două feluri de numere apar mai jos și nu trebuie amestecate:

- **Măsurat de antrenare**: din raportul păstrat în `dbo.Models.Report` (setul fix de test,
  validarea out-of-fold). Sunt numerele oficiale.
- **Diagnostic**: modelele stocate, rulate din nou de sesiune pe toate cele 644 de poze
  (`diagnose_model.py`). Pe pozele de test reproduce exact matricea din raport; pe pozele de
  antrenare predicțiile **nu sunt out-of-fold** (rețelele finale le-au văzut), deci nu spun
  nimic despre generalizare. Orice prag „încercat” pe test în diagnostic este doar ilustrativ:
  pragul nu se alege pe setul de test.

## Fișierele din acest folder

| Fișier | Ce conține |
|---|---|
| `report-run1.json`, `report-run2.json` | Rapoartele celor două antrenări, cum sunt în `dbo.Models.Report` |
| `meta-run1.json`, `meta-run2.json` | `meta.json` al fiecărui model (prag, meta-model, fuziune) |
| `per-image-run1.csv`, `per-image-run2.csv` | Diagnostic: o linie pe poză — probabilitate, verdict, scorul fiecărui model, pixeli adevărați / preziși / comuni pe fiecare tip |
| `images.csv` | Lista pozelor citită din bază (id, cheia fișierului, etichetă, parte, nume original, cheia măștii, pixeli de defect) — intrarea diagnosticului |
| `gpu-telemetry.csv` | O măsurătoare pe minut în timpul rulării 2: placa video, procesor, memorie liberă |
| `diagnose_model.py`, `summarise.py` | Scripturile care au produs CSV-urile și rezumatele (doar citire; se rulează cu `ml\.venv\Scripts\python.exe -I`) |

## Ce s-a rulat

| | Rularea 1 | Rularea 2 |
|---|---|---|
| Rând `TrainingRuns` / model | 1 / modelul 1 (**Champion**) | 2 / modelul 2 (**Challenger**) |
| Cheia modelului | `8F5824F9-6089-4A19-B7C1-4C3041DCF2D4` | `26D5913B-3000-4A52-AB0A-A03FB55207FF` |
| Versiunea serverului | 0.8.0 | 0.10.0 |
| Pornită (ora locală) | 2026-12-06 19:04 | 2026-12-13 22:15:13 |
| Durata | 8 577 s (2 h 23 min) | 9 530 s (2 h 39 min), +11 % |
| Regula pragului | limita de ratări | **automată („balanced”)** |
| Dataset | același (`DatasetStamp` `0x4DDEEB68…`), 644 de poze, evaluarea 2 (galben, scor 87) | același |
| Seed | 1 | 1 |
| Antrenare / test | 305 OK + 209 defect / 77 OK + 53 defect | la fel |

Același dataset și același seed: diferențele dintre rulări vin doar din schimbările de cod
dintre 0.8.0 și 0.10.0 (regula pragului, `dice_present_only` la SegFormer, harta comună
`class_networks`). Confirmare din diagnostic: scorurile PatchCore și U-Net++ sunt **identice
la 5 zecimale** între cele două modele pe toate pozele verificate (de exemplu poza 598:
PatchCore 1.70027, U-Net++ 0.70008 în ambele). Deci antrenarea este reproductibilă, iar tot ce
s-a schimbat în scoruri vine de la SegFormer și de la meta-model.

**Atenție:** modelul 2 este Challenger. Champion-ul folosit de inspecție este încă modelul 1
(cel cu 45 de piese bune respinse din 77). Promovarea se face din pagina Training, „Make
champion”; sesiunea nu a făcut-o.

## Rezultatul pe setul de test (măsurat de antrenare)

| | Rularea 1 | Rularea 2 |
|---|---|---|
| Prag | 0.0381 | **0.4751** |
| Defecte prinse / ratate (din 53) | 53 / 0 | 51 / **2** |
| Piese bune respinse (din 77) | **45** | **2** |
| Acuratețe (interval 95 %) | 65.4 % [56.5 – 73.5] | **96.9 % [92.3 – 99.2]** |
| Rata de ratări | 0 % | 3.8 % [0.5 – 13.0] |
| Rata de respingeri false | 58.4 % | 2.6 % [0.3 – 9.1] |
| AUROC ansamblu | 0.9985 | 0.9988 |
| AUROC PatchCore / SegFormer / U-Net++ | 0.8439 / 0.8333 / 0.9926 | 0.8439 / **0.9859** / 0.9926 |
| Chipping (27 poze): detectate / tip corect / IoU | 27 / 0 / 0 | 25 / **25** / **0.469** |
| Porosity (26 poze): detectate / tip corect / IoU | 26 / 26 / 0.826 | 26 / 26 / 0.857 |
| Epoci păstrate SegFormer / U-Net++ (rețeaua finală) | 31 / 54 | 55 / 54 |

Poze greșite în rularea 2: ratate **435** și **598** (ambele Chipping), respinse fals **164**
și **235** (ambele din seria cu lumină variabilă).

Ținta proiectului este 99 %. Limita de jos a intervalului este 92.3 %, deci ținta **nu este
susținută**. Cu 130 de poze de test nici nu poate fi: evaluarea datasetului spune că setul
susține cel mult 97.6 % și cere 300 de poze de test (`test_set_too_small`).

## Validarea out-of-fold (măsurat de antrenare, rularea 2)

- AUROC ansamblu 0.984; PatchCore 0.9076, SegFormer 0.9531 (era 0.9042), U-Net++ 0.9445.
- Pragul 0.4751 (regula „balanced”): 12 defecte ratate din 209 (5.7 %), 17 piese bune
  respinse din 305 (5.6 %).
- Tabelul pragului (out-of-fold):

| Ratări permise | Prag | Ratate | Piese bune respinse (din 305) |
|---|---|---|---|
| 0 ‰ | 0.0213 | 0 | 156 |
| 5 ‰ | 0.0295 | 1 | 104 |
| 10 ‰ | 0.0358 | 2 | 80 |
| 20 ‰ | 0.0471 | 4 | 56 |
| 30 ‰ | 0.0861 | 6 | 31 |
| 50 ‰ | 0.2575 | 10 | 23 |
| 100 ‰ | 0.6172 | 20 | 9 |

- Harta comună (din logul aplicației, IoU out-of-fold):
  - Chipping: SegFormer + U-Net++ 0.3847, doar SegFormer 0.3675, doar U-Net++ 0.3312 → ascultă de amândouă.
  - Porosity: SegFormer + U-Net++ 0.8444, doar SegFormer 0.8363, doar U-Net++ 0.6719 → ascultă de amândouă.

De observat: out-of-fold ansamblul este vizibil mai slab decât pe test (AUROC 0.984 față de
0.9988; „zero ratări” costă 156 de piese bune din 305). Predicțiile out-of-fold pe poză **nu
sunt păstrate nicăieri**, deci nu se poate vedea care sunt cele 12 defecte și 17 piese bune
greșite — vezi „Ce lipsește”.

## Diagnostic: unde stau pozele de test față de prag (rularea 2)

- Piese bune (77): probabilitate mediană 0.022, percentila 95 = 0.124; cele mai mari:
  0.110, 0.124, 0.244, 0.490, 0.556.
- Defecte (53): mediană 0.995, percentila 5 = 0.958; cele mai mici: 0.145, 0.420, apoi 0.958.
- Între 0.25 și 0.95 sunt doar 4 poze, toate cele 4 greșeli plus poza bună 45 (0.244). Restul
  de 125 sunt separate curat.
- Ilustrativ, numărul de greșeli pe test la alte praguri: 0.10 → 0 ratate, 5 respinse;
  0.20 – 0.40 → 1 ratată, 2–3 respinse; 0.475 → 2 și 2; 0.50 → 2 și 1; 0.60 → 2 și 0.
  Zona 0.2 – 0.6 este plată (3–4 greșeli), deci pragul ales nu stă pe o muchie.

Cele patru poze greșite și vecina lor:

| Poză | Adevăr | Nume original | Probabilitate | PatchCore | SegFormer | U-Net++ | Pixeli de defect |
|---|---|---|---|---|---|---|---|
| 598 | Chipping | `test3_Live_Chipping_Rotation__5_deg_and_-5_deg_9.jpg` | 0.145 | 1.700 | 0.000 | 0.700 | 82 |
| 435 | Chipping | `test1_Live_Chipping_Lighting_Ambient_Light_Var_14.jpg` | 0.420 | 1.710 | 0.000 | 0.931 | 16 |
| 235 | OK | `test1_Live_Normal_Lighting_Ambient_Light_Var_321.jpg` | 0.490 | 1.671 | 0.000 | 0.990 | — |
| 164 | OK | `test1_Live_Normal_Lighting_Ambient_Light_Var_212.jpg` | 0.556 | 1.905 | 0.000 | 0.945 | — |
| 45 (corectă) | OK | `test0_Live_Normal_None_None_15.jpg` | 0.244 | 1.665 | 0.762 | 0.162 | — |

Toate patru au același tipar: **doar U-Net++ „vede” ceva, SegFormer tace, PatchCore este în
zona normală** (mediana PatchCore pe piese bune este 1.69, pe defecte 2.02). Din scorurile pe
care le are meta-modelul, defectul 435 (U-Net++ 0.93) și piesa bună 235 (U-Net++ 0.99) nu pot
fi despărțite de niciun prag. Pe niciuna dintre cele două poze ratate harta comună nu are
niciun pixel de Chipping (0 pixeli preziși). Poza 164 este pe lista `underexposed_images` a
evaluării datasetului.

Pe serii (din numele original; test): `test0` (fără variații) 34 de poze, 0 greșeli; `test1`
(lumină ambientală variabilă) 40 de poze, 1 ratată + 2 respinse; `test2` (poziție) 36, 0
greșeli; `test3` (rotație) 20, 1 ratată. Trei din patru greșeli sunt în seria cu lumină.

## Diagnostic: segmentarea pe test (rularea 2)

| Tip | Poze | IoU pe pixeli | Pixeli adevărați / preziși / comuni | IoU mediu pe poză | Poze fără niciun pixel prezis |
|---|---|---|---|---|---|
| Chipping | 27 | 0.469 | 2 289 / 2 359 / 1 484 | 0.454 (mediană 0.442) | 2 (cele două ratate) |
| Porosity | 26 | 0.857 | 1 050 / 1 154 / 1 017 | 0.853 (mediană 0.864) | 0 |

Chipping după mărimea defectului (pixeli în copia de lucru 512×512):

| Mărime | Poze | IoU mediu | Probabilitate minimă | Detectate |
|---|---|---|---|---|
| ≤ 30 px | 7 | 0.318 | 0.420 | 6 |
| 31 – 100 px | 11 | 0.562 | 0.145 | 10 |
| 101 – 300 px | 9 | 0.426 | 0.995 | 9 |

Porosity: ≤ 30 px — 7 poze, IoU 0.807; 31 – 100 px — 19 poze, IoU 0.870; toate detectate.

De observat: la Chipping numărul de pixeli preziși este aproape egal cu cel adevărat, dar se
suprapun doar ~63 %: rețelele găsesc defectul, însă conturul nu se potrivește. La măști de
zeci de pixeli, o deplasare de 1–2 pixeli taie IoU-ul la jumătate, deci IoU-ul strict poate
fi o măsură prea aspră aici. Nu există pixeli de un tip preziși pe poze care nu îl au (un
singur pixel de Porosity pe poza 466).

## Diagnostic: poze de antrenare pe care modelul final tot le greșește (rularea 2)

Rețelele finale au avut aceste poze în datele lor (antrenare sau bucata internă de oprire
timpurie) și verdictul este totuși greșit. Sunt primele de privit cu ochiul liber — pot fi
etichete sau măști greșite.

| Poză | Etichetă | Nume original | Probabilitate | PatchCore | SegFormer | U-Net++ | Pixeli de defect |
|---|---|---|---|---|---|---|---|
| 25 | OK | `test0_Live_Normal_None_None_127.jpg` | 0.866 | 1.538 | 0.997 | 0.879 | — |
| 105 | OK | `test0_Live_Normal_None_None_80.jpg` | 0.698 | 1.597 | 1.000 | 0.906 | — |
| 230 | OK | `test1_Live_Normal_Lighting_Ambient_Light_Var_291.jpg` | 0.971 | 1.670 | 0.989 | 0.993 | — |
| 141 | OK | `test1_Live_Normal_Lighting_Ambient_Light_Var_185.jpg` | 0.510 | 1.907 | 0.996 | 0.082 | — |
| 215 | OK | `test1_Live_Normal_Lighting_Ambient_Light_Var_276.jpg` | 0.526 | 1.559 | 0.000 | 0.996 | — |
| 385 | Chipping | `test0_Live_Chipping_None_None_1.jpg` | 0.040 | 1.878 | 0.001 | 0.025 | 7 |
| 526 | Chipping | `test2_Live_Chipping_Position__5__to_-5__9.jpg` | 0.015 | 1.616 | 0.001 | 0.028 | 58 |
| 576 | Chipping | `test3_Live_Chipping_Rotation__5_deg_and_-5_deg_10.jpg` | 0.390 | 1.876 | 0.000 | 0.856 | 21 |

Pozele 25, 105 și 230 sunt etichetate OK, dar **ambele** rețele de segmentare indică un
defect cu aproape 1.0: candidate serioase de etichetă greșită (sau de semn pe piesă care nu a
fost socotit defect). 385 este pe lista `tiny_mask` (7 pixeli), 215 pe lista
`underexposed_images`. La 385 și 526 nu vede nimic niciun model, deși au mască.

## Ce a adus fiecare schimbare (diagnostic, pe test)

- Modelul 1 la pragul lui (0.038): 0 ratate, 45 respinse. Același model 1, ilustrativ la
  pragul 0.475: 1 ratată (598), 2 respinse (164, 235). Deci **aproape tot câștigul de
  acuratețe vine din regula pragului**, nu din rețele.
- Reparația SegFormer (`dice_present_only`) a adus harta de Chipping (IoU 0 → 0.469, tipul
  corect 0 → 25 din 27) și AUROC-ul SegFormer pe test 0.83 → 0.99.
- Efect secundar: meta-modelul ascultă acum mai mult de SegFormer (coeficientul pentru
  `segformer.max_probability` a trecut de la −0.30 la +0.51, cel pentru
  `unetpp.max_probability` de la 1.72 la 1.16, PatchCore de la 1.35 la 0.96). Poza 435, pe
  care o vede doar U-Net++, a coborât de la 0.511 la 0.420, sub prag: una dintre cele două
  ratări este „prețul” acestei mutări de greutate.
- De la rularea 1 la 2, pe test: 43 de respingeri false corectate, 2 rămase, 2 ratări noi.

## Timp și calculator (rularea 2)

- 22:15:13 pornire → 00:23:22 pragul ales (validarea încrucișată terminată): **7 689 s, 81 %**.
  00:23:22 → 00:54:04 rețelele finale + test: 1 842 s, 19 %.
- Telemetrie (147 de măsurători, una pe minut, de la 22:24):
  - Utilizarea plăcii: mediană 98 %, sub 90 % doar în 6 % din măsurători. Placa nu așteaptă
    după date.
  - **Temperatura: 85 – 89 °C tot timpul** (mediană 87 °C; 69 % din măsurători ≥ 87 °C).
    Puterea ~58 W, frecvența ~1 920 MHz, cu scăderi la 1 500 – 1 750 MHz. De verificat dacă
    placa este limitată termic sau de modul de alimentare al laptopului.
  - Memoria plăcii: mediană 5.3 GB, dar **vârfuri de 7.2 – 7.9 GB din 8 GB** la 22:35, 23:30 și
    00:20 – 00:23 (ultimul chiar înainte de alegerea pragului). La 23:30 memoria liberă a
    calculatorului a scăzut la **0.9 GB**. Aproape de limită: un pas în plus și driverul trece
    pe memoria partajată (mult mai lent) sau antrenarea cade.
  - Procesor: mediană 8 %.
- Diagnosticul a rulat 644 de poze în 45 s (lot de 8, cu citirea fișierelor): ~70 ms pe poză.

## Ce știm deja despre dataset (evaluarea 2, scor 87, galben)

- `test_set_too_small`: 130 de poze de test, ar trebui 300; susține cel mult 97.6 %.
- `underexposed_images`: 26 de poze (între ele 164, 215, 136, 150, 176); `overexposed_images`: 4.
- `tiny_mask`: 6 poze (385, 451, 503, 519, 522, 594).
- `estimate_below_target`: estimarea cu PatchCore redus stă la 0.857 AUROC și curba este
  **plată** (0.836 → 0.857 → 0.849 → 0.858 de la 57 la 228 de poze OK): mai multe piese bune
  nu ajută PatchCore pe acest produs.
- Din `memory.md`: aceeași piesă fizică apare în mai multe serii și poate fi și în antrenare,
  și în test; defectele sunt foarte mici la 512×512 (Chipping: mediană 59 px, minim 7 px).

## Întrebări pentru analiză (ipoteze, neverificate)

1. **Etichete.** Pozele 25, 105, 230 (și 141, 215, 164, 235) au într-adevăr piese bune? 385 și
   526 au masca la locul ei? Trebuie privite în pagina Dataset. Dacă sunt greșite, o parte din
   „erori” dispare fără nicio schimbare de cod.
2. **Defecte mici.** Chipping are zeci de pixeli în 512×512, iar PatchCore lucrează la 384 cu
   o grilă de 48 (o celulă = 8 px). Ar ajuta o zonă de interes mai strânsă, o rezoluție mai
   mare sau lucrul pe bucăți (tiles)? Costul în timp și memorie trebuie socotit — memoria
   plăcii este deja la limită.
3. **PatchCore.** AUROC 0.84 pe test, 0.91 out-of-fold, curbă plată la evaluare. Merită
   schimbat (rezoluție, straturi) sau contribuția lui la meta-model este mai mult zgomot?
4. **Meta-modelul.** Cazul „doar U-Net++ vede” (435 față de 235) nu se poate despărți cu o
   regresie logistică pe trăsăturile actuale. De încercat: trăsături de acord între rețele,
   mărimea / forma zonei prezise, sau alt model mic — verificat doar out-of-fold.
5. **Lumina.** 3 din 4 greșeli de test și 3 din 5 respingeri false din antrenare sunt în seria
   cu lumină variabilă, iar pozele subexpuse apar des printre greșeli. De încercat:
   augmentare mai puternică de luminozitate / contrast sau normalizarea expunerii.
6. **Măsura hărții.** IoU strict pe măști de zeci de pixeli pedepsește deplasări de 1–2 px.
   Merită raportat și un IoU cu toleranță sau „defect găsit la locul lui” (da / nu)?
7. **Setul de test.** 130 de poze nu pot susține 99 %. Câte poze ar trebui adăugate și cum se
   evită ca aceeași piesă să fie și în antrenare, și în test (grupare pe piesă, nu doar pe
   aproape-duplicate)? Numerele de test de acum pot fi optimiste din acest motiv.
8. **Timp.** 81 % din timp este validarea încrucișată (5 părți × 2 rețele × până la 60 de
   epoci). Opțiuni: 3 părți, oprire timpurie mai strânsă în părți, pornire de la ponderile
   anterioare la re-antrenare. Ce se pierde din calitatea pragului?
9. **Căldură și memorie.** 87 °C constant la 58 W: câștigă ceva un suport cu răcire sau modul
   „performanță”? Care etapă urcă memoria plăcii la 7.9 GB (predicția out-of-fold? PatchCore?)
   și se poate micșora lotul acolo?
10. **Pragul.** Regula automată a dat 2 + 2 pe test, într-o zonă plată. Pentru o linie reală,
    o ratare costă mai mult decât o respingere: merită o regulă care cântărește diferit cele
    două greșeli (de exemplu pragul 0.10 ar fi dat ilustrativ 0 ratate și 5 respinse pe test)?

## Ce lipsește ca analiza să fie completă

- **Predicțiile out-of-fold pe poză** nu sunt salvate: nu se știe care sunt cele 12 defecte și
  17 piese bune greșite la validare și nici cum arată scorurile lor. Ar fi cea mai utilă
  adăugire la jobul de antrenare (un fișier lângă model sau în raport).
- **Timpul pe etapă și pe parte** nu apare în raport (doar durata totală); împărțirea de mai
  sus vine din două linii de log.
- **Curbele de învățare** (pierderea și scorul de validare pe epocă) nu sunt păstrate: nu se
  poate spune dacă 60 de epoci sunt prea multe sau prea puține (SegFormer s-a oprit la 55 din
  60, U-Net++ la 54).
- Pozele greșite nu au fost privite: sesiunea a adunat doar numere.

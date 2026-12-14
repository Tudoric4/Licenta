# Fluxul aplicației

Diagrama de mai jos este schema proiectului, transcrisă în Mermaid ca să poată fi modificată
odată cu codul. Față de schema inițială au fost adăugate două elemente, marcate cu „nou”:

- **0.5 Selectare proiect** — aplicația este generală, deci fiecare produs sau linie este un
  proiect separat, cu dataset, tipuri de defecte și model Champion proprii.
- **1.4 Evaluare dataset** — verifică dacă pozele sunt suficiente și bine făcute înainte de
  antrenare.

Un element a fost modificat: **0.3** pornea serverul Python și GPU-ul imediat după login. Acum
serverul pornește doar când e nevoie de el și se oprește singur după o perioadă fără
activitate, ca să nu țină RAM, VRAM și placa NVIDIA ocupate degeaba (decizie din 2026-11-30,
detalii în `docs/plan.md`, Pasul 3).

```mermaid
flowchart TD
    subgraph S0["Etapa 0 — Acces și inițializare aplicație (WPF + SQL Server)"]
        A1["0.1 Ecran login<br/>(Admin / Operator)<br/>Verificare credențiale în SQL Server"]
        A2{"0.2 Autentificare<br/>validă?"}
        A3["0.3 Server Python pornit la cerere<br/>(antrenare, evaluare, inspecție)<br/>oprit după inactivitate"]
        A4["0.4 Dashboard principal<br/>(acces pe roluri)"]
        A5["0.5 Selectare proiect<br/>(produs / linie) — nou"]
        AX["Acces blocat /<br/>mesaj de eroare"]
        A1 --> A2
        A2 -- Da --> A3
        A2 -- Nu --> AX
        AX --> A1
        A3 --> A4
        A4 --> A5
    end

    subgraph S1["Etapa 1 — Pregătire și antrenare inițială (rol: Admin)"]
        B1["1.1 Încărcare produse bune (OK)"]
        B2["1.2 Adnotare defecte cu unealta Brush<br/>(mască la pixel + tip defect)"]
        B3[("1.3 Dataset propriu<br/>512×512, imagini + măști PNG")]
        B4{"1.4 Evaluare dataset — nou<br/>suficiente poze,<br/>făcute corect?"}
        B5["1.5 Antrenare inițială<br/>generare model activ v1 (Champion)"]
        BX["Recomandări:<br/>ce poze mai trebuie adăugate"]
        B1 --> B3
        B2 --> B3
        B3 --> B4
        B4 -- Da --> B5
        B4 -- Nu --> BX
        BX --> B1
    end

    subgraph S2["Etapa 2 — Inspecție producție (rol: Operator / Admin)"]
        C1["2.1 Sursă: folder (batch)<br/>sau cameră live (OpenCvSharp4,<br/>locală sau de rețea prin RTSP)"]
        C2["2.2 Trimitere imagine"]
        subgraph ENS["2.3 Ansamblu hibrid activ (model Champion)"]
            M1["PatchCore<br/>(anomalii)"]
            M2["SegFormer<br/>(global)"]
            M3["U-Net++<br/>(local)"]
            M4["Meta-model:<br/>Logistic Regression"]
            M1 --> M4
            M2 --> M4
            M3 --> M4
        end
        C4["2.4 Afișare verdict OK / DEFECT<br/>+ tip defect + overlay"]
        C5[("2.5 Salvare istoric<br/>în SQL Server")]
        C1 --> C2
        C2 --> M1
        C2 --> M2
        C2 --> M3
        M4 --> C4
        C4 --> C5
    end

    subgraph S3["Etapa 3 — Feedback live și re-antrenare automată (Champion vs. Challenger)"]
        D1["3.1 Feedback operator pe linie<br/>butoane OK / NOK (+ Brush rapid opțional)"]
        D2[("3.2 Coadă imagini noi<br/>salvate în dataset + SQL")]
        D3{"3.3 S-au strâns<br/>N imagini noi?"}
        D4["3.4 Trigger automat:<br/>antrenare model nou (Challenger)"]
        D5{"3.5 Comparație pe setul fix de test:<br/>Challenger > Champion?"}
        D6a["3.6a Promovare Challenger<br/>înlocuire ponderi + reload GPU + log SQL"]
        D6b["3.6b Păstrare Champion<br/>log raport în SQL"]
        DW["Continuă colectarea"]
        D1 --> D2
        D2 --> D3
        D3 -- "Da (prag atins)" --> D4
        D3 -- Nu --> DW
        D4 --> D5
        D5 -- "Da (mai bun)" --> D6a
        D5 -- "Nu (mai slab)" --> D6b
    end

    A5 -- "Modul antrenare" --> B1
    A5 -- "Modul antrenare" --> B2
    A5 -- "Modul inspecție" --> C1
    B5 -- "Încărcare în VRAM" --> ENS
    C4 -- "Validare live (opțional)" --> D1
    D6a -- "Actualizare model activ" --> ENS
```

## Reguli care nu se văd în diagramă

- Setul fix de test de la 3.5 se pune deoparte o singură dată per proiect și nu intră
  niciodată în antrenare. Imaginile venite din feedback (3.2) merg doar în antrenare.
- Meta-modelul de la 2.3 se antrenează pe predicții out-of-fold ale celor trei modele, altfel
  ar învăța pe predicții făcute pe date deja văzute.
- Re-antrenarea de la 3.4 trece din nou prin evaluarea datasetului de la 1.4.

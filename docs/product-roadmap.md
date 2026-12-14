# Roadmap de produs AI Task Relay

Perioadă de lucru propusă: 14 decembrie 2026 – 14 martie 2027. Ordinea priorităților este Plan mode și întrebări interactive, validarea fluxului desktop, apoi rutarea între furnizori. Primele două etape formează pragul propus pentru următorul release Windows. Începerea etapei de rutare depinde de închiderea problemelor care blochează acel release.

## Punct de plecare

- Cel mai recent tag local este `v1.3.2`. Pe `master`, commit-urile `1d15d77` și `c52b2fe` introduc Plan mode și întrebări interactive pentru Codex și Claude. Există și modificări locale în adaptoare, sesiunea desktop și teste. Primul pas este să stabilim ce intră în buildul candidat după revizuirea acestor modificări.
- Raportul pentru 1.3.1 consemnează trecerea secțiunilor 0–3 după verificări manuale suplimentare. La testul scurt de rutare, schimbarea a avut loc la primul mesaj, când nivelul de utilizare era deja cunoscut. Concluziile raportului se aplică buildului testat. [Raportul 1.3.1](walkthroughs/walkthrough-1.3.1.md)

## Săptămânile 1–2 · Plan mode și întrebări interactive

**Rezultat pentru utilizator.** Poate cere un plan, răspunde în chat și decide explicit când începe implementarea, cu oricare dintre cei doi furnizori.

- Revizuim modificările locale și verificăm ce tipuri de răspuns acceptă fiecare adaptor. Acoperim opțiunile, textul liber unde este disponibil, întrebările succesive și diferențele de comportament vizibile în interfață.
- Exercităm traseul complet în desktop pentru fiecare furnizor. Activăm Plan mode, trimitem o cerere care necesită clarificări, răspundem, primim planul și trecem explicit la implementare.
- Verificăm cu fixture-uri locale Stop în timp ce o întrebare așteaptă răspuns, trimiterea dublă și revenirea la chat după un turn întrerupt. Adăugăm teste țintite pentru regresiile identificate.

**Criteriu de acceptare.** Răspunsul ajunge o singură dată la întrebarea corectă, implementarea începe după o acțiune explicită, iar Stop închide întrebarea pendentă și permite un turn nou. Parcursul este verificat pe desktop cu Codex și Claude.

## Săptămânile 3–4 · Handoff, Stop și istoric în buildul candidat

**Rezultat pentru utilizator.** Poate muta lucrul între furnizori în același worktree, opri un turn și relua conversația după redeschidere.

- Rulăm testele soluției și verificăm versiunea și SHA-256 ale artefactului Windows x64. Folosim un proiect de test separat pentru walkthrough și consemnăm buildul și versiunile CLI. [Ghidul de walkthrough](release-walkthrough.md)
- Repetăm handoff-ul în ambele direcții, cu o previzualizare editată. Verificăm că furnizorul următor preia fișierele din același worktree, iar commitul de bază și lista de stash-uri rămân intacte.
- Verificăm Stop în timpul unui turn cu proces copil și în timpul unei verificări de colaborare. Înregistrăm timpul până când Send revine și confirmăm că procesele acelui turn s-au închis înainte de o nouă scriere.
- Verificăm redeschiderea normală, recuperarea după închidere în timpul unui turn, No-save și Delete history pe date de test. Confirmăm păstrarea fișierelor din worktree.

**Criteriu de lansare.** Testele automate și scenariile desktop obligatorii trec pe același artefact candidat. Raportul include rezultatele pe scenariu și dovezile observate. Regresiile care afectează aprobările, scrierea în worktree sau recuperarea istoricului blochează lansarea până la remediere și retestare.

## Lunile 2–3 · Rutare și schimbare la limite de utilizare

**Rezultat pentru utilizator.** Poate anticipa ce furnizor va primi următorul mesaj și poate vedea de ce s-a făcut o schimbare.

- Fixăm așteptările pentru modurile manual și automat, datele de utilizare necunoscute sau expirate, pragurile de rezervă, overage, limitele confirmate și erorile tranzitorii. Verificăm și cazul în care furnizorul alternativ este indisponibil.
- Acoperim cu fixture-uri decizia luată înainte de trimitere când utilizarea este deja cunoscută, precum și schimbarea la mesajul următor când datele sosesc în timpul turnului anterior. Verificăm istoricul explicației și comportamentul după redeschidere.
- Îmbunătățim mesajele din transcript și Settings astfel încât utilizatorul să vadă furnizorul ales, motivul schimbării și acțiunile disponibile. Verificăm că mesajul și schimbarea efectivă corespund aceleiași decizii.

**Criteriu de acceptare.** Fiecare caz din matrice produce destinația și explicația așteptate. O limită confirmată și o eroare temporară au rezultate distincte. Un mesaj trimis din chat produce cel mult un turn activ cu drept de scriere.

## Plan de execuție

### 1. Stabilizăm Plan mode

- [ ] Revizuim diff-ul local și stabilim ce intră în următorul release. **Livrabil** — lista schimbărilor și a cazurilor de test pentru fiecare furnizor.
- [ ] Rulăm testele țintite pentru adaptoare, întrebări și sesiunea desktop. Remediem defectele confirmate și reluăm testele afectate.
- [ ] Cu aprobarea pentru sesiunile live, parcurgem în desktop fluxul întrebare → răspuns → plan → implementare cu Codex și Claude. Înregistrăm versiunile CLI și rezultatele, inclusiv Stop și reluarea conversației. Închidem etapa când criteriul de acceptare din săptămânile 1–2 este îndeplinit.

### 2. Validăm și pregătim release-ul Windows

- [ ] După etapa 1, rulăm testele soluției și construim artefactul Windows x64. Înregistrăm commitul, versiunea executabilului și SHA-256.
- [ ] Rulăm walkthrough-ul pe artefactul candidat într-un proiect de test separat. Documentăm rezultatele pentru handoff în ambele direcții, Stop, revenirea după întrerupere, No-save și Delete history. Pentru rulările cu furnizori reali obținem aprobarea înainte de consumul de cotă.
- [ ] Remediem regresiile care blochează lansarea. Dacă schimbăm buildul, repetăm verificările afectate și confirmăm pragul de lansare pe noul artefact. **Livrabil** — build verificat și raport de walkthrough pentru același artefact.

### 3. Îmbunătățim rutarea

- [ ] După închiderea blocajelor de release, definim o matrice cu intrările, destinația, momentul schimbării și explicația așteptată pentru fiecare caz din lunile 2–3.
- [ ] Verificăm matricea cu fixture-uri locale, corectăm deciziile unde rezultatul diferă și actualizăm explicațiile din transcript și Settings.
- [ ] Rulăm verificările de rutare și regresie, inclusiv după redeschidere. **Livrabil** — matrice verificată și rezultate consemnate pentru criteriul de acceptare al etapei.

## Verificări și revizuire

- Începem cu teste țintite și fixture-uri locale. Orice sesiune live care poate consuma cotă sau genera costuri se desfășoară după aprobarea utilizatorului. Pentru cazurile rare de limită folosim fixture-uri, fără să epuizăm intenționat cota.
- La finalul fiecărei etape actualizăm rezultatele, blocajele și prioritățile următoare. Ferestrele calendaristice sunt estimări de lucru. La finalul celor trei luni, alegerea următorului obiectiv se bazează pe regresiile rămase și pe feedbackul despre fluxurile lansate.

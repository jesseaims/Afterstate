# JConfiguration

Applica un profilo di impostazioni quando si apre un gioco o un'app e rimette tutto com'era quando si chiude. Funziona offline, senza account, telemetria o privilegi di amministratore.

## Avvio

1. Scarica [**JConfiguration.exe**](https://github.com/jesseaims/JConfiguration/releases/latest/download/JConfiguration.exe). Serve solo **Windows 10/11 x64**: .NET è già incluso.
2. Mettilo dove vuoi, per esempio in `%LOCALAPPDATA%\Programs\JConfiguration`, e aprilo. L'exe non ha una firma digitale, quindi Windows può mostrare un avviso al primo avvio.
3. Chiudendo la finestra l'app resta nell'area di notifica. Per terminarla usa **Esci** nel menu dell'icona.

L'avvio con Windows è spento. Si attiva e si disattiva da **Impostazioni → Avvia JConfiguration con Windows**; quali giochi seguire all'accesso si sceglie [profilo per profilo](#monitoraggio-allaccesso-a-windows). Se sposti l'exe, aprilo una volta: il percorso registrato si aggiorna da solo.

Per disinstallare: spegni l'avvio con Windows, scegli **Esci**, poi elimina l'exe e le cartelle `%LOCALAPPDATA%\JConfiguration` e `%TEMP%\.net\JConfiguration`.

## Se usi già lo script RobrunStretch: disattivalo

Lo script RobrunStretch, da cui è nato il profilo ROB RUN, cambia le stesse impostazioni. JConfiguration non lo tocca, ma avvisa se è in esecuzione.

1. Chiudi ROB RUN.
2. Nella cartella in cui hai installato lo script esegui `Disinstalla avvio automatico.bat`. Toglie il collegamento dall'avvio, ferma lo script e reimposta la risoluzione predefinita.
3. In JConfiguration controlla il profilo **ROB RUN**, usa **Anteprima e prova**, poi accendi **Profilo abilitato** e salva.

Per tornare allo script disabilita il profilo ed esegui `1 - Installa avvio automatico.bat`.

## Usare i profili

A sinistra c'è l'elenco delle app, a destra il profilo selezionato. Con la finestra stretta l'elenco si apre dal pulsante ☰.

**Creare un profilo**

1. Premi **Aggiungi applicazione** e scegli un file .exe, un processo aperto o scrivi il nome dell'eseguibile.
2. In **All'avvio** premi **Aggiungi azione**, cerca il tipo e imposta il valore.
3. **Anteprima e prova** mostra i valori attuali e quelli nuovi. La prova si annulla dopo 15 secondi se non confermi.
4. Accendi **Profilo abilitato** e premi **Salva** (`Ctrl+S`).

**Modificare una regola.** Seleziona il profilo e premi la riga: i parametri si aprono lì. Ritardo, condizioni e priorità sono in **Opzioni avanzate**. Le modifiche, interruttori compresi, valgono solo dopo **Salva**. Se cambi profilo prima, l'app chiede se salvare o scartare.

**Logo.** Ogni profilo usa l'icona del suo eseguibile. Se indica solo il nome, l'app cerca il file fra i processi aperti, le app registrate in Windows e i giochi già riconosciuti da Windows. Se non lo trova, mostra l'iniziale finché non rileva l'app aperta. Per un logo tuo premi quello accanto al nome, scegli un'immagine o l'icona di un altro programma e salva. L'immagine viene rimpicciolita e copiata nel profilo, quindi resta anche se sposti il file originale ed è compresa nell'esportazione.

**Ripristino.** Con **Ripristina alla chiusura** la stessa riga imposta il valore e lo rimette a posto: per alzare e riabbassare il volume basta un'azione. Aprendo la riga puoi scegliere un valore preciso invece di quello precedente. La scheda **Alla chiusura** riepiloga questi ripristini e accetta azioni aggiuntive.

**Primo piano.** Scheda facoltativa, per azioni legate al passaggio da una finestra all'altra.

**Launcher.** Per Minecraft Java il gioco è `javaw.exe`, avviato dal launcher. In **Applicazione**, con **Solo i processi che avvia** il profilo ignora il launcher e segue il gioco.

**Più istanze.** Il profilo parte con la prima istanza e termina con l'ultima.

**Importazione.** Un profilo importato è disabilitato e non monitorato all'accesso. Se avvia comandi o chiude app va anche esaminato e approvato.

Gli esempi ROB RUN, Minecraft e Rainbow Six Siege sono modificabili e disabilitati. Siege è riconosciuto dai nomi `RainbowSix.exe` e `RainbowSix_Vulkan.exe`; il secondo non è stato verificato. Se il gioco non viene rilevato, aprilo e controlla il nome con **Aggiungi eseguibile → Dai processi aperti**.

## Monitoraggio all'accesso a Windows

Servono due interruttori, con compiti diversi:

| Interruttore | Dove | Cosa decide |
|---|---|---|
| Avvia JConfiguration con Windows | Impostazioni | Se l'app parte nell'area di notifica all'accesso |
| Monitora automaticamente all'accesso a Windows | Ogni profilo | Se quel profilo viene seguito da subito |

- L'accesso non avvia giochi e non esegue azioni. Le azioni partono quando l'eseguibile viene rilevato, anche se era già aperto. Il caso «già aperto» si può cambiare in **Applicazione → Se l'app è già aperta**.
- Gli altri profili abilitati risultano **Non monitorato**. Per seguirli fino all'uscita dall'app premi **Monitora ora** nel profilo, oppure **Monitora «nome»** nel menu dell'icona.
- Se apri tu JConfiguration, tutti i profili abilitati vengono monitorati. Se è già nell'area di notifica, riaprire la finestra non cambia nulla.
- L'opzione del profilo è spenta nei profili nuovi, duplicati e importati. Cambiarla vale dal prossimo accesso.

## Solo impostazioni di Windows

Interruttore del profilo pensato per i giochi competitivi. È acceso nell'esempio Rainbow Six Siege.

| Consentite, con i loro ripristini | Bloccate |
|---|---|
| Risoluzione e frequenza | Avviare, aprire o chiudere programmi, file e URL |
| Volume di uscita, microfono e applicazione | Script e comandi |
| Velocità del puntatore di Windows | DPI hardware Razer, che parla direttamente con il mouse |
| | Scala dello schermo e uscita audio predefinita, sperimentali |
| | Notifica e attesa |

Il blocco è nel motore: vale anche per azioni già salvate nel profilo, che restano visibili con il motivo ma non vengono eseguite. L'esempio ROB RUN ha la modalità spenta perché usa i DPI Razer.

**Cosa fa l'app rispetto ai giochi, con qualsiasi profilo**

- Riconosce un gioco dall'elenco dei processi di Windows, dal percorso dell'eseguibile e dall'evento di sistema che segnala la finestra in primo piano.
- Per leggere il percorso e sapere quando il gioco si chiude chiede a Windows due accessi limitati al processo: informazioni di base e attesa della chiusura. Nessuno dei due permette di leggerne o scriverne la memoria.
- Non inietta DLL, non simula tasti o mouse, non contiene macro e non modifica i file dei giochi.
- Uno script o un programma che aggiungi tu a un profilo fa ciò per cui è scritto: JConfiguration non lo controlla.

Questa è una descrizione del funzionamento, non una garanzia: JConfiguration non è stata valutata né approvata da alcun produttore di anti-cheat. Per un gioco specifico valgono le sue regole.

## Recuperare le impostazioni

- **Ripristina impostazioni**, nella finestra o nel menu dell'icona, riporta subito i valori originali.
- **Sospendi automazioni** ripristina e ferma i profili finché non li riprendi.
- **Esci** ripristina prima di chiudere.
- Dopo un crash basta riaprire JConfiguration: i valori originali sono salvati su disco prima di ogni modifica. Se il gioco è ancora aperto il profilo resta applicato e l'originale viene conservato.
- Se l'interfaccia non si apre, premi `Win+R` ed esegui il percorso dell'exe seguito da `--restore`:

  ```
  "C:\percorso\di\JConfiguration.exe" --restore
  ```

Nel recupero dopo un crash, se nel frattempo hai cambiato a mano un valore, la tua scelta viene rispettata. Se un monitor o un mouse non risponde, il ripristino resta in sospeso e viene ritentato.

La cartella dati è `%LOCALAPPDATA%\JConfiguration`:

| File | Contenuto |
|---|---|
| `profiles.json` | Profili |
| `settings.json` | Preferenze |
| `recovery.json` | Valori originali ancora da ripristinare. Non eliminarlo con un profilo applicato |
| `activity.log` | Registro, a dimensione limitata |

## Se due profili cambiano la stessa impostazione

Ogni impostazione di ogni dispositivo è decisa separatamente: un profilo può controllare il volume mentre un altro controlla lo schermo. Vince la **priorità** più alta, quella del profilo o quella scelta nelle opzioni avanzate dell'azione; a parità vince il profilo più in alto nell'elenco. Quando il vincitore si chiude, il valore passa al successivo, e solo l'ultimo ripristina l'originale. La riga dell'azione segnala quali altri profili abilitati toccano la stessa impostazione, con la loro priorità. La pagina **Attività** mostra chi decide, chi attende e perché.

## Le azioni

| Azione | Da sapere |
|---|---|
| Risoluzione e frequenza | Solo modalità dichiarate dal driver. La modifica è temporanea e non tocca l'EDID |
| Scala dello schermo | Sperimentale: usa un metodo non documentato. Va abilitata in Impostazioni |
| Velocità del puntatore | Il cursore 1–20 di Windows. Non cambia i DPI e i giochi con input grezzo la ignorano |
| DPI hardware Razer | Stesso protocollo dello script originale. Valore temporaneo, la memoria del mouse non viene modificata |
| Volume di uscita, microfono, applicazione | Alcuni driver ignorano il volume: in quel caso l'azione segnala l'errore |
| Uscita audio predefinita | Sperimentale. Va abilitata in Impostazioni |
| Avvia, chiudi, apri, esegui | Girano con i tuoi permessi. Non sono reversibili come le impostazioni |
| Notifica, attesa | Utili fra un'azione e l'altra |

**Tre cose diverse chiamate «DPI».** I *DPI hardware* sono la sensibilità del sensore del mouse. La *velocità del puntatore* è un moltiplicatore di Windows. La *scala* ingrandisce testo e finestre. Lo script ROB RUN cambiava i primi: 800 in gioco, 1600 fuori.

**Risoluzione assente dall'elenco.** Creala nel pannello NVIDIA (Cambia risoluzione → Personalizza), provala lì, poi riapri la riga dell'azione. JConfiguration non forza modalità non dichiarate. Per l'immagine stirata il ridimensionamento del pannello NVIDIA può prevalere.

**Tastiera Wooting.** Negli SDK pubblici non risulta una funzione documentata per cambiare profilo. La strada ufficiale è App Linking di Wootility, spiegata in Impostazioni → Guida a Wooting App Linking.

## Compilare e provare

Serve l'SDK .NET 8 o successivo. Dalla cartella del progetto:

```powershell
dotnet test tests/JConfiguration.Tests
dotnet publish src/JConfiguration.App -c Release -o dist -p:PublishSingleFile=true -p:DebugType=none
```

Chiudi JConfiguration prima di pubblicare, altrimenti l'exe è bloccato. L'exe così ottenuto pesa circa 2 MB e richiede [.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) x64 installato.

Quello delle release include .NET e si crea così:

```powershell
dotnet publish src/JConfiguration.App -c Release -o dist/release --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none
```

Non è compresso di proposito: la compressione dimezza il file ma raddoppia la memoria usata nell'area di notifica.

Il progetto è compilato per `net8.0-windows` così basta l'SDK 8, ma l'exe piccolo usa il runtime più recente installato, per esempio .NET 10 LTS. L'exe delle release include invece .NET 8.0.34. .NET 8 non è più supportato da novembre 2026: quando installi l'SDK 10, cambia `TargetFramework` in `net10.0-windows` dentro `Directory.Build.props` e aggiorna la versione nel comando delle release.

I test normali usano dispositivi simulati e un piccolo programma di prova. Quelli che cambiano davvero le impostazioni e le ripristinano sono disattivati; si scelgono così:

```powershell
$env:JCFG_HARDWARE = "pointer,razer,audio,session,default,display,scale"
dotnet test tests/JConfiguration.Tests
Remove-Item Env:JCFG_HARDWARE
```

Con `--data-dir <cartella>` l'app usa dati separati, comodi per gli esperimenti. `--tray` la avvia senza finestra, monitorando tutti i profili abilitati. `--login` è quello usato dall'avvio con Windows: monitora solo i profili con l'opzione di accesso.

### Struttura

- `src/JConfiguration.Core`: profili, riconoscimento dei processi, motore, conflitti, recupero.
- `src/JConfiguration.Windows`: schermo, audio, mouse, processi e catalogo delle azioni.
- `src/JConfiguration.App`: interfaccia WPF e area di notifica.

### Aggiungere un'azione

1. Per un'impostazione reversibile implementa `IResourceAdapter` (leggi e scrivi) e `ISettingHandler` (parametri). Per un comando basta `ICommandHandler`. `PointerSpeedAdapter` e `PointerSpeedAction` in `Mouse.cs` sono l'esempio più breve.
2. Registrala in `Catalog.Create`.

Editor, validazione, anteprima, conflitti e recupero funzionano senza altro codice. Imposta `RequiresReview` se può avviare o chiudere programmi.

- `Touches` elenca le impostazioni coinvolte e serve a segnalare i conflitti nell'editor.
- `WindowsNative` va messo a `true` solo per impostazioni native di schermo, audio o puntatore. Se non lo dichiari, l'azione è bloccata da «Solo impostazioni di Windows».

## Prestazioni misurate

Exe piccolo, senza .NET incluso, 6 dicembre 2026, Windows 11, 16 core logici, .NET 10.0.11, 15 profili di cui 2 in attesa, controllo ogni 2 secondi.

| Misura | Valore | Metodo |
|---|---|---|
| Avvio, finestra visibile | 739–756 ms; 833 ms il primo | 6 avvii, dal lancio alla prima finestra visibile |
| Avvio nel tray, motore attivo | 367–376 ms | 5 avvii, dal lancio alla riga «Avviata» del registro |
| CPU a riposo nel tray | 0,24% di un core (0,015% del totale) | Tempo CPU del processo su 180 s |
| Memoria nel tray | 29 MB privati, 98 MB di working set | Contatori di Windows, finestra mai aperta |
| Memoria nel tray dopo aver chiuso la finestra | 37 MB privati, 128 MB di working set | Come sopra, 30 s dopo la chiusura |
| Memoria con finestra aperta | 67 MB privati, 157 MB di working set | Come sopra |

Il working set comprende librerie condivise con altri programmi. Gli avvii sono a cache calda: il primo dopo l'accensione del PC sarà più lento.

## Limiti

- Un'app senza finestra può essere rilevata con un ritardo pari all'intervallo di controllo (2 secondi). Se si apre e si chiude tra due controlli può sfuggire.
- Le app avviate come amministratore possono nascondere il percorso o rifiutare la chiusura. In quel caso usa la corrispondenza per nome.
- Razer Synapse, il pannello NVIDIA o altri programmi possono cambiare le stesse impostazioni mentre un profilo è attivo.

## Licenza

[MIT](LICENSE). I caratteri Manrope e IBM Plex Mono sono inclusi con licenza OFL, nei file accanto ai caratteri.

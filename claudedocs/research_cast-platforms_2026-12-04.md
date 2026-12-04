# Il cast a speaker LAN oltre Sonos: ricerca fact-finding (2026-12-04)

Task: stabilire se il meccanismo "cast a speaker Sonos" sviluppato nel fork jf43 generalizza ad altre piattaforme speaker. Questo documento riporta fatti con fonti; non decide il prodotto.

Metodo: sola lettura. Fonti web lette il 2026-12-04 con crw (search + scrape). Ogni claim fattuale porta una fonte inline `[N]`; i fatti volatili (stato di progetti, versioni) hanno due fonti indipendenti oppure l'etichetta "fonte singola". Ciò che non sono riuscito a verificare è marcato NOT_FOUND. Il meccanismo di riferimento è descritto nell'assessment locale del fork (file `claudedocs/assessment_fork-jf43_2026-12-04.md`): dopo la pipeline Alexa, `SonosQueueCaster` parla SOAP UPnP AVTransport con lo speaker sulla porta 1400, legge l'UDN da `device_description.xml`, poi `RemoveAllTracksFromQueue`, `AddURIToQueue` con metadati DIDL-Lite, `SetAVTransportURI` a `x-rincon-queue:{UDN}#0`, `Seek TRACK_NR`, `Play`, e accoda in background il resto della coda. Zero dipendenze NuGet, SOAP scritto a mano: vincolo di design da preservare.

## Q1a. Le operazioni di coda in stile Sonos esistono altrove?

Verdetto: no. `x-rincon-queue` e le azioni di coda sono estensioni PROPRIETARIE Sonos; non esistono in nessuno standard UPnP e nessun altro ecosistema mainstream le implementa su AVTransport.

I fatti che reggono il verdetto:

1. Lo standard AVTransport:1 (SDCP del 2002-06-25) definisce ESATTAMENTE questo set di azioni: `SetAVTransportURI`, `SetNextAVTransportURI`, `GetMediaInfo`, `GetTransportInfo`, `GetPositionInfo`, `GetDeviceCapabilities`, `GetTransportSettings`, `Stop`, `Play`, `Pause`, `Record`, `Seek`, `Next`, `Previous`, `SetPlayMode`, `SetRecordQualityMode`, `GetCurrentTransportActions` (e `PrepareForConnection` nelle versioni con connessioni virtuali). Nessuna azione `AddURIToQueue`/`RemoveAllTracksFromQueue`/`ReorderTracksInQueue`, e nessuno schema URI di coda. La sezione 6.5 ("Application to vendor-specific streaming") contempla esplicitamente URI definiti dal vendor: la porta esiste, ma ciò che ci passa sopra non è standardizzato `[S1]`. La revisione AVTransport:2 (annesso del 2010-10-06) esiste come PDF `[S2]`; non ho fatto il diff azione-per-azione in questa sessione, ma `SetNextAVTransportURI` resta il meccanismo standard per il gapless anche nella prassi attuale `[S6]`.
2. `x-rincon-queue:<UDN>#0` compare nel codice di controllo solo in contesti Sonos: il plugin Vera per Sonos lo definisce come costante locale `QUEUE_URI = "x-rincon-queue:%s#0"` `[S3]`; SoCo (la libreria Python di riferimento per Sonos) elenca la gestione della coda tra le funzionalità specifiche Sonos `[S4]`; nelle discussioni Home Assistant gli URI `x-rincon-*` sono trattati come caso speciale Sonos che richiede `EnqueuedURIMetaData` dedicato `[S5]`. Insieme al punto 1: schema proprietario, verifica incrociata.
3. Chi HA una coda nativa sul device la espone con protocolli propri, non via AVTransport estesa: HEOS (Denon/Marantz) ha una coda nativa manovrabile via HEOS CLI, protocollo JSON su Telnet porta 1255, con canali `PlayUrl` ("Plays a media file located at the URL"), `Queue` e `ClearQueue` nell'implementazione openHAB che cita la specifica ufficiale Denon `[S10][S11]`. Non ho trovato evidenza che gli speaker HEOS espongano anche un MediaRenderer UPnP: NOT_FOUND.
4. Lo standard alternativo per la coda sul renderer esiste e si chiama OpenHome (Linn): aggiunge un servizio Playlist al renderer (fino a 1000 tracce) `[S55]`, e BubbleUPnP Server è lo strumento noto che AGGIUNGE compatibilità OpenHome a renderer UPnP/DLNA generici (più transcodifica verso Chromecast) `[S54]`. I device che parlano OpenHome nativamente sono la famiglia Linn e pochi altri (integrazione Gladys "Linn & OpenHome") `[S58]`. openhome.org non era raggiungibile da questo ambiente (errore SSL del renderer), quindi OpenHome è documentato qui via fonti secondarie.
5. WiiM/LinkPlay: nessuna azione di coda trovata sul loro renderer UPnP: NOT_FOUND per `AddURIToQueue` su WiiM; il renderer WiiM è un MediaRenderer standard con `SetAVTransportURI` e, dal firmware recente, `SetNextAVTransportURI` `[S39][S40][S42]`.

Conseguenza architetturale (questa è inferenza, marcata come tale): il valore distintivo dell'approccio Sonos, cioè la coda che vive SULLO speaker e che Alexa-on-device e i tasti fisici governano nativamente, si riproduce altrove solo su piattaforme con coda nativa propria (HEOS via CLI; i Sonos appunto). Su un renderer UPnP generico la coda deve vivere nel controllore, che guida le transizioni con polling + `SetNextAVTransportURI` (il modello del bridge LMS, vedi Q3).

## Q1b. Renderer UPnP/DLNA generici (classe b): chi funziona davvero

Tabella per marca. "Classe" segue la tassonomia del task: (b) = solo SetAVTransportURI + Play + Seek su MediaRenderer standard; dove il vendor ha un protocollo proprio lo segnalo.

| Piattaforma | RUolo verificato | Evidenza | Note pratiche |
|---|---|---|---|
| WiiM / LinkPlay | (b): MediaRenderer standard; `SetNextAVTransportURI` presente nello stack, storicamente buggato | Thread WiiM "Gapless mode (setNextURI) issues for UPnP interface" (2023, attivo su 5 pagine): lo stack rifiutava a volte il next-URI nei 20s finali di traccia, salti di brani, riproduzione che si fermava a fine traccia `[S39]`; pagina 5 recente: firmware 4.6.517037 + LMS UPnP/DLNA Bridge v2.2.2 con gapless "passthrough" funzionante `[S40]`; citazione ASR più vecchia: "WiiM UPnP built-in renderer does not support gapless playback" `[S41]`; forum MusicBee: per il gapless bisogna attivare setNextURI `[S42]` | Nessuna coda UPnP. Esiste anche un'API HTTP LinkPlay proprietaria (integrazione HA su libreria pywiim) `[S44]` |
| Bose SoundTouch | (b) + API Web proprietaria ufficiale | API Web SoundTouch ufficiale v1.0 (specifica Bose del 2026-01-07; PDF ufficiale anche del 2025-12-18): HTTP/XML su 8090, WebSocket su 8080, sorgenti che includono AMAZON (Alexa embedded) `[S12][S13][S14]`. Il dispositivo espone ANCHE un AVTransport UPnP su porta 8091 che accetta `SetAVTransportURI` + `Play` con URL `http://` (rifiuta `https://` con errore fuorviante) `[S12]`. Riscontro incrociato: utente Jellyfin riesce a fare PlayTo a una SoundTouch 300 (ma senza controllo successivo) `[S16]` | URI singolo, nessuna coda documentata. Nota di contesto: la documentazione comunitaria registra lo shutdown cloud Bose (i server di notifica non risolvono più), la via UPnP non ne dipende `[S12]`. I Bose Smart nuovi (app Bose Music) non sono coperti: NOT_FOUND |
| Onkyo / Pioneer | (b) sui network AVR; protocollo di controllo eISCP senza URL | Report utente Emby: AVR Onkyo visibile come DLNA player e pilotato in push dall'app Synology DS Audio `[S47]`. eISCP/ISCP (TCP 60128) è un protocollo di controllo (volume, input), non trasporta URL `[S45][S46]` | La via URL passa solo dal renderer DLNA, per modello |
| Denon / Marantz | HEOS = coda nativa via protocollo proprio (JSON Telnet 1255); DMR UPnP sugli AVR: fonti secondarie | HEOS CLI Protocol Specification ufficiale Denon `[S10]`; binding openHAB con canali PlayUrl/Queue/ClearQueue `[S11]`. Per il DMR UPnP sugli AVR: fonte secondaria che elenca Denon/Marantz tra i renderer UPnP/DLNA `[S38]`; NON ho trovato conferma primaria che gli speaker HEOS espongano UPnP AVTransport: NOT_FOUND | Due strade distinte: CLI HEOS (ricca, con coda) o DMR DLNA dell'AVR (povera) |
| Yamaha MusicCast | YXC = API HTTP/JSON di controllo (la stessa dell'app MusicCast); DLNA presente sui device; play di URL via YXC: NOT_FOUND | yamaha-cli: protocollo YamahaExtendedControl su HTTP locale `[S48]`; thread openHAB: per far suonare uno stream serve accendere lo speaker, settare l'input e avviare lo stream `[S49]`; guida che usa MusicCast come DLNA player `[S50]`; YXC-50 con server DLNA Twonky `[S51]`. MusicCast ha integrazione Alexa ufficiale ("Alexa, ask MusicCast to play Favourite 1 in the kitchen") `[S57]` | Il push a DMR MusicCast è supportato da fonti secondarie; verifica per modello |
| Bluesound / BluOS | NESSUN protocollo aperto | KB ufficiale BluOS: "BluOS does not support UPnP or DLNA" `[S36]`; richiesta community di renderer DLNA aperta da anni `[S37]` | CONFLITTO da segnalare: un blog del 2026 elenca Bluesound tra i renderer UPnP/DLNA `[S38]`; la fonte ufficiale vince, il blog è sbagliato o si riferisce a qualcosa d'altro. Classe (c) senza protocollo aperto: di fatto non indirizzabile |
| AVR e TV in generale | (b) è il denominatore comune dei network receiver | HA docs: i DMR DLNA sono controllabili con play_media via URL; avverte che alcuni device (es. TV Samsung) sono pignoli sulla sorgente `[S19]` | La varianza per modello è il rischio strutturale della classe |

## Q1c. Protocolli completamente diversi

Chromecast / Google Cast: protocollo CASTV2, connessione TLS sulla porta 8009, messaggi binari length-prefixed con envelope protobuf e payload JSON; keepalive PING/PONG; scoperta via mDNS `[S22]`. Il Default Media Receiver integrato riproduce URL multimediali (audio/video) senza app custom: è il modello di pychromecast ("Start the default media receiver and play any online media") `[S23]` e la documentazione HA Cast `[S24]`. Le API sender di Google gestiscono code multimediali lato receiver (queueing documentato) `[S25]`. Quindi: sì, il self-hosted può mandare un URL HTTP a un device Cast; è il modello di OwnTone e VLC `[S30][S59]`.

AirPlay 2: protocollo reverse-engineered; per i receiver AirPlay 2 l'autenticazione MFi via `/auth-setup` è "always the case" (documentazione pyatv) `[S29]`. Il sender NON spinge un URL: stabilisce RTSP e streama lui i byte audio (PCM/ALAC) con timing; per questo i progetti sender maturi sono media server completi (OwnTone, che serve AirPlay 1 e 2, Chromecast, Roku, browser e uscita locale `[S30]`) o client specializzati. La cronaca community stima 3-4 anni per il reverse engineering di AirPlay 2 (fonte singola, secondaria) `[S33]`. Un sender AirPlay 2 in C# ESISTE: streamsemble, multi-room, con RTSP/plist/TLV8, pairing HAP e crypto FairPlay (fonte singola) `[S32]`. Il panorama open è sbilanciato sui receiver (shairport-sync è solo receiver `[S28]`; "the open AirPlay landscape is all receiver, wrong language, or stuck in 2014" `[S31]`).

Bluetooth (A2DP): non è un protocollo di cast di URL; il ruolo source richiede lo stack audio del sistema operativo (BlueZ + PipeWire, che implementa A2DP con più codec `[S34][S35]`). Da un plugin C# dentro un container Jellyfin non è praticabile: servirebbe l'adattatore BT dell'host e il routing audio di PipeWire, fuori dal perimetro del plugin.

## Q2. Implementazioni mature, .NET e dipendenze

| Protocollo | Progetti maturi (non .NET) | .NET | Dipendenza NuGet richiesta | Self-hosted può castare URL HTTP? |
|---|---|---|---|---|
| UPnP AVTransport (SOAP) | bridge LMS-uPnP (C) `[S43]`, openHAB, HA dlna_dmr | il SOAP a mano del fork jf43 (già zero-dep) | nessuna | Sì: è il modello stesso |
| HEOS CLI (JSON/Telnet 1255) | binding openHAB `[S11]`, heos-api npm, heos-rs | non trovata libreria .NET dedicata: NOT_FOUND | nessuna (JSON su socket TCP) | Sì: comando play_stream/PlayUrl `[S11]` |
| Google Cast (CASTV2) | pychromecast (2710 stelle al 2026-11-20) `[S23]`, node-castv2 e derivati `[S22]` | SharpCaster (SDK + CLI) `[S26]`; GoogleCast NuGet v1.7.0 netstandard2.0 `[S27]` | con libreria: una NuGet; a mano: protobuf (l'envelope è piccolo e il payload è JSON, quindi codificabile a mano) | Sì, via Default Media Receiver `[S23][S24]` |
| AirPlay 2 | OwnTone (sender+server, C) `[S30]`, pyatv (Python) `[S29]` | streamsemble (C#, sender AirPlay 2; fonte singola) `[S32]` | nessuna NuGet nota; servirebbe portare RTSP+timing RTP+crypto HAP/FairPlay (fonte singola) | No: si streamano byte, non URL |
| Bluetooth A2DP | BlueZ + PipeWire (stack OS) `[S34]` | fuori perimetro .NET | n/d | No |

Valutazione .NET: per Chromecast la via zero-dep è fattibile in linea di principio (envelope protobuf minimale + JSON + mDNS), complessità M-L; esistono due librerie .NET se il vincolo NuGet venisse rilassato. Per AirPlay 2 la via zero-dep è irrealistica: la crypto di pairing e il timing RTP sono un lavoro L-XL con un solo precedente .NET noto.

## Q3. Prior art nell'ecosistema

Jellyfin: il plugin DLNA ufficiale (`jellyfin/jellyfin-plugin-dlna`, release 14 di ~3 mesi fa, quindi ~settembre 2026, 203 commit, ancora attivo con il fix "Fix seeking in transcoded PlayTo streams" fuso ~2 mesi fa) implementa il PlayTo verso renderer DLNA, incluso il transcode `[S15]`. Il DLNA è uscito dal core da Jellyfin 10.9 ed è distribuito solo come plugin `[S17][S18]`. Il remote web "Play On" verso i device DLNA esiste ed è testato dagli utenti (il caso Bose SoundTouch 300 sopra citato viene da lì) `[S16]`. Quindi in casa Jellyfin l'astrazione "play verso un renderer UPnP" esiste già: un nostro caster UPnP NON riscoprirebbe il protocollo, semmai riuserebbe o convivrebbe con quella implementazione.

Home Assistant: modella il DMR DLNA come entità `media_player` con `play_media` che accetta un URL HTTP (consigliano http e IP, non https e hostname) `[S19]`; l'azione `play_media` ha `enqueue: add/next/play/replace` "only available on media players that support a queue" `[S20]` (evoluzione della vecchia enqueue booleana `[S21]`). È il riferimento per l'astrazione generica: un'entità per target, un solo verbo play_media(URL, enqueue), capacità dichiarate per integrazione.

Music Assistant: server musicale con architettura a provider che instrada l'audio verso "DLNA devices, AirPlay speakers, Chromecast" e altri; esiste perfino un plugin che ESPONE un receiver DLNA virtuale per far arrivare audio da app esterne (Qobuz, BubbleUPnP, foobar2000, mconnect, Kodi) verso qualsiasi output `[S53]`. È il precedente più completo di astrazione multi-piattaforma dei target di cast.

LMS / Lyrion: il bridge `philippe44/LMS-uPnP` (ora nei repo terzi ufficiali LMS) trasforma i player UPnP/DLNA in Squeezebox: il SERVER possiede la coda e guida il renderer `[S43]`; è usato attivamente anche sui WiiM (vedi [S40]). Per Alexa: esiste una skill Alexa per Lyrion Music Server su GitHub `[S52]` e da anni circolano skill community per controllare Squeezebox via Alexa (menzione forum) `[S60]`. Non ho trovato alcun ALTRO progetto pubblico che combini una skill Alexa custom con il cast diretto a speaker UPnP sulla LAN: il fork jf43 sembra il primo; NOT_FOUND per ulteriori precedenti.

OwnTone: server audio self-hosted le cui uscite sono AirPlay 1/2, Chromecast, Roku, browser e audio locale `[S30]`; precedente dell'approccio "il server possiede la coda e spinge a protocolli eterogenei".

BubbleUPnP Server: aggiunge OpenHome (playlist/coda) ai renderer UPnP generici e fa da ponte Chromecast; la community foobar2000 lo usa proprio perchè i Chromecast NON sono renderer DLNA nativi `[S54][S56]`.

## Q4. Input per la raccomandazione (per piattaforma)

| Piattaforma | Classe di riuso | Complessità | Rischio singolo principale |
|---|---|---|---|
| Sonos (già nel fork) | same-code | M (già stimata) | API locale SOAP non documentata ufficialmente: l'API ufficiale Sonos è il Control API via cloud gateway `[S7]`; l'interfaccia UPnP locale resta de facto, usata da tutto l'ecosistema community `[S8][S9]`, e il comportamento Amazon/Sonos è già cambiato senza preavviso a luglio 2026 (contestoo del fork) |
| Bose SoundTouch | same-code con adattamento (stesso SOAP, endpoint su 8091 anziché 1400; o API Web XML su 8090) | S/M | Nessuna coda sul device: una traccia per volta, l'URI deve essere `http://` (https rifiutato) `[S12]`; linea product legacy dopo lo shutdown cloud Bose |
| WiiM / LinkPlay | same-code (SOAP AVTransport standard) | M | Stack UPnP storicamente fragile su transizioni e next-URI (salti e stop documentati nel thread ufficiale) `[S39]`; niente coda UPnP: il plugin deve guidare le transizioni con polling + SetNextAVTransportURI, il modello del bridge LMS |
| Denon / Marantz HEOS | adapted-code (trasporto nuovo: JSON su Telnet 1255) | M/L | Architettura vicina a Sonos (coda nativa + PlayUrl) ma protocollo a connessione persistente con heartbeat; alcune funzioni richiedono login HEOS `[S11]`; due implementazioni parallele (SOAP e CLI) se si vogliono sia AVR che speaker |
| Yamaha MusicCast | adapted-code (YXC HTTP/JSON per controllo) | M | Nessuna evidenza di play di URL arbitrari via YXC: NOT_FOUND; la via URL passa dal renderer DLNA per modello, con la triade accendi/input/stream `[S48][S49]` |
| Onkyo / Pioneer | same-code (DMR DLNA standard) | M | eISCP non trasporta URL `[S45][S46]`: tutto poggia sul DMR DLNA del singolo modello; evidenza pratica solo da report utente `[S47]` |
| AVR/TV generici | same-code | M | Compatibilità per modello: i device "pignoli sulla sorgente" (es. Samsung) falliscono il play anche quando il protocollo è corretto `[S19]` |
| Chromecast / Google Cast | new-protocol-work | L | mDNS + TLS 8009 + envelope protobuf: fattibile zero-dep ma è il pezzo di wire più grosso dopo AirPlay; code receiver-side presenti `[S25]`; alternativa: una NuGet (`GoogleCast`/SharpCaster) che viola il vincolo |
| AirPlay 2 | new-protocol-work | L/XL | Il sender streama BYTE audio, non URL: cambierebbe la natura del caster (encoder audio + RTSP + timing nel plugin); pairing MFi obbligatorio `[S29]`; un solo precedente .NET (fonte singola) `[S32]` |
| Bluetooth A2DP | new-protocol-work | XL / fuori perimetro | Richiede lo stack BT dell'host (BlueZ + PipeWire) e non ha semantica di URL `[S34][S35]` |
| Bluesound / BluOS | non fattibile con API aperte | n/d | BluOS dichiara di non supportare UPnP/DLNA `[S36]`; nessun protocollo locale documentato |

Osservazioni trasversali per la decisione (inferenze mie, non fatti):

1. La classe (b) SENZA coda nativa sposta la proprietà della coda nel controllore. Il cast di lancio (una traccia o un "primo brano + poi guida io") è riusabile quasi gratis; il valore "album concatenati nativamente" del tier A Sonos si ottiene solo duplicando il modello del bridge LMS: polling di posizione, `SetNextAVTransportURI` in anticipo, gestione dei rifiuti del renderer. Questo è il vero costo nascosto della generalizzazione, non il SOAP.
2. I comandi vocali di trasporto (pausa, next) su renderer generici non passano dal device ma dall'Echo: la skill deve intercettarli e tradurli in azioni AVTransport standard (Play/Pause/Next/Previous sono nello standard `[S1]`). È il tier B del fork, e su classe (b) funziona allo stesso modo.
3. "Alexa embedded che governa la coda nativa" esiste solo dove Alexa è nello speaker: Sonos, Bose SoundTouch (sorgente AMAZON `[S12]`), HEOS sui modelli che la montano, MusicCast via skill ufficiale `[S57]`.
4. Il plugin DLNA di Jellyfin è già il "play to" dell'ecosistema: qualunque astrazione generica dovrebbe prima decidere se convivere o integrarsi con quella superficie, anziché nascere come secondo control point UPnP nello stesso server.

## Verificato, inferito, non trovato

Verificato con fonte primaria o doppia fonte: lista azioni standard AVTransport:1 `[S1]`; x-rincon-queue e azioni coda come estensioni vendor fuori standard `[S1][S3][S4][S5]`; HEOS CLI con PlayUrl/coda `[S10][S11]`; API Web SoundTouch ufficiale (spec 2026-01-07) e AVTransport UPnP su 8091 con rifiuto https `[S12][S13][S16]`; BluOS senza UPnP/DLNA `[S36][S37]` (con conflitto segnalato `[S38]`); CASTV2 TLS/8009/protobuf `[S22]`; Default Media Receiver che riproduce URL `[S23][S24]`; AirPlay 2 con auth sempre richiesta `[S29]`; OwnTone multi-output `[S30]`; plugin DLNA Jellyfin con PlayTo attivo `[S15][S16][S17]`; modello HA play_media/enqueue `[S19][S20]`; bridge LMS-uPnP `[S43]`; skill Alexa per Lyrion `[S52]`.

Inferito (marcato nel testo): lo schema x-rincon-queue come "solo Sonos" deriva dall'assenza nello standard più l'uso esclusivo Sonos nelle fonti; le conseguenze architetturali della classe (b) senza coda; la fattibilità zero-dep dell'envelope CASTV2.

NOT_FOUND: DMR UPnP sugli speaker HEOS; play di URL via YXC; azioni coda su WiiM; API locale per i Bose Smart (Bose Music); libreria .NET per HEOS CLI; progetti pubblici oltre jf43 che combinano skill Alexa custom e cast UPnP LAN; contenuto azioni di AVTransport:2 non diffato in questa sessione; openhome.org irraggiungibile (SSL), OpenHome documentato via secondarie.

## Fonti (tutte consultate il 2026-12-04)

1. [S1] UPnP Forum, "AVTransport:1 Service Template Version 1.01", upnp.org, documento datato 2002-06-25. https://upnp.org/specs/av/UPnP-av-AVTransport-v1-Service.pdf
2. [S2] Open Connectivity Foundation, "AVTransport:2 Service" (annesso 2010-10-06). https://openconnectivity.org/wp-content/uploads/2015/11/UPnP-av-AVTransport-v2-Service.pdf
3. [S3] toggledbits/Sonos-Vera, L_SonosSystem1.lua (costante x-rincon-queue). https://github.com/toggledbits/Sonos-Vera/blob/master/L_SonosSystem1.lua
4. [S4] SoCo/SoCo, repository GitHub (gestione coda Sonos). https://github.com/SoCo/SoCo
5. [S5] Home Assistant Community, thread Sonos "Playing all tracks" (URI x-rincon-playlist e EnqueuedURIMetaData). https://community.home-assistant.io/t/sonos-playing-all-tracks-playing-folder-from-cifs-share/18042
6. [S6] Symfonium support, thread "XiaoAi Pro speaker keeps looping" (SetNextAVTransportURI come metodo standard). https://support.symfonium.app/t/xiaoai-pro-speaker-keeps-looping-the-same-track-instead-of-advancing-to-the-next-one/13971
7. [S7] rottenwifi blog, "Can Claude Control Sonos over MCP" (Control API JSON via cloud gateway), senza data. https://blog.rottenwifi.com/can-claude-control-sonos-over-mcp-what-the-official-connector-and-apis-allow/
8. [S8] w3tutorials, "Unleashing the Power of Sonos API with Node.js" (controllo locale via UPnP), senza data. https://www.w3tutorials.net/blog/sonos-api-nodejs/
9. [S9] packages.ecosyste.ms, homebridge-sonos-local (SOAP/UPnP locale; ultima release 1.0.13 oltre un anno fa). https://packages.ecosyste.ms/registries/npmjs.org/packages/homebridge-sonos-local
10. [S10] Denon, "HEOS CLI Protocol Specification" (PDF ufficiale). https://assets.denon.com/documentmaster/us/heos_cli_protocolspecification-version.pdf
11. [S11] openHAB, binding Denon HEOS (Telnet 1255; canali PlayUrl/Queue/ClearQueue; link alla spec v1.17). https://www.openhab.org/addons/bindings/heos/
12. [S12] AfterTouch (gesellix), "Bose SoundTouch Web API - Endpoints Overview", pagina modificata 2026-11-29, verificata contro la specifica ufficiale Bose v1.0 del 2026-01-07 (include AVTransport UPnP su porta 8091). https://gesellix.github.io/Bose-SoundTouch/docs/reference/API-ENDPOINTS/
13. [S13] Bose, "SoundTouch Web API" PDF ufficiale (licenza + specifica), datato 2025-12-18. https://cdn.arstechnica.net/wp-content/uploads/2026/01/2025.12.18-SoundTouch-Web-API.pdf
14. [S14] thlucas1, SoundTouch Plus Wiki (endpoint aggiuntivi). https://github.com/thlucas1/homeassistantcomponent_soundtouchplus/wiki/SoundTouch-WebServices-API
15. [S15] jellyfin/jellyfin-plugin-dlna, repository GitHub (release v14 ~3 mesi fa; PR #254 PlayTo seek ~2 mesi fa). https://github.com/jellyfin/jellyfin-plugin-dlna
16. [S16] jellyfin-plugin-dlna issue #26, "DLNA Play On remote is broken for Bose Soundtouch 300". https://github.com/jellyfin/jellyfin-plugin-dlna/issues/26
17. [S17] Edgepedia, "List of UPnP AV media servers and clients" (DLNA fuori dal core da Jellyfin 10.9). https://www.edgepedia.org/list-of-upnp-av-media-servers-and-clients
18. [S18] Jellyfin Forum, "JF 10.9.11 cant play on with DLNA plugin". https://forum.jellyfin.org/t-jf-10-9-11-cant-play-on-with-dlna-plugin
19. [S19] Home Assistant, integrazione DLNA Digital Media Renderer (documentazione corrente 2026.12). https://www.home-assistant.io/integrations/dlna_dmr/
20. [S20] Home Assistant, azione media_player.play_media (enqueue add/next/play/replace; documentazione corrente 2026.12). https://www.home-assistant.io/actions/media_player.play_media/
21. [S21] home-assistant/architecture issue 765 (evoluzione enqueue, storico). https://gitmemories.com/home-assistant/architecture/issues/765
22. [S22] slushie/browser-castv2, README (descrizione protocollo CASTV2, TLS 8009, pacchetti length-prefixed). https://github.com/slushie/browser-castv2
23. [S23] home-assistant-libs/pychromecast, repository GitHub ("Start the default media receiver and play any online media"; 2710 stelle al 2026-11-20 secondo il mirror github.day). https://github.com/home-assistant-libs/pychromecast
24. [S24] Home Assistant, integrazione Cast (Default Media Receiver e formati supportati). https://current--home-assistant-docs.netlify.app/integrations/cast
25. [S25] Google for Developers, "Queueing | Cast" (API sender per code mediali). https://developers.google.cn/cast/docs/android_sender/queueing
26. [S26] Tapanila/SharpCaster, SDK e CLI C# per Chromecast. https://github.com/Tapanila/SharpCaster
27. [S27] NuGet, pacchetto GoogleCast 1.7.0 (.NET Standard 2.0). https://www.nuget.org/packages/GoogleCast
28. [S28] mikebrady/shairport-sync, repository GitHub (receiver AirPlay/AirPlay 2). https://github.com/mikebrady/shairport-sync
29. [S29] pyatv, "Protocols" (auth-setup MFi sempre richiesto per AirPlay 2). https://pyatv.dev/documentation/protocols/
30. [S30] OwnTone, sito e repository (uscite AirPlay 1/2, Chromecast, Roku, browser, locale). https://owntone.github.io/owntone-server/ e https://github.com/owntone/owntone-server
31. [S31] akustikrausch/airplay2-sender-cpp, README (panorama sender AirPlay). https://github.com/akustikrausch/airplay2-sender-cpp
32. [S32] aprilmaccydee/streamsemble, sender AirPlay 2 multi-room in C# (fonte singola). https://github.com/aprilmaccydee/streamsemble
33. [S33] DietPi forum, thread su shairport-sync AirPlay 2 ("3-4 anni di reverse engineering"; fonte singola, secondaria). https://dietpi.com/forum/t/req-devel-branch-of-shairport-sync-for-airplay-2/11233/13
34. [S34] Collabora, "Implementing Bluetooth LE Audio & Auracast on Linux systems" (PipeWire e profili BT incluso A2DP), 2025-11-24. https://www.collabora.com/news-and-blog/blog/2025/11/24/implementing-bluetooth-le-audio-and-auracast-on-linux-systems/
35. [S35] ArchWiki, "Bluetooth headset" (A2DP sink/source via PipeWire). https://wiki.archlinux.org/title/Bluetooth_headset
36. [S36] BluOS Support, "Does BluOS support UPnP?" ("BluOS does not support UPnP or DLNA"). https://support.bluos.net/hc/en-us/articles/360000219867-Does-BluOS-support-UPnP
37. [S37] Bluesound community, "Add DLNA renderer support, separate from multi-room audio". https://support1.bluesound.com/hc/en-us/community/posts/360036990074-Add-DLNA-renderer-support-separate-from-multi-room-audio
38. [S38] bitmuse.app, "Play Music from a Mac to a Denon, Marantz or UPnP/DLNA Player" (elenco renderer UPnP; CONFLITTO con S36 su Bluesound). https://bitmuse.app/upnp-dlna-mac
39. [S39] WiiM Forum, "Gapless mode (setNextURI) issues for UPnP interface", thread iniziato 2023-02-20. https://forum.wiimhome.com/threads/gapless-mode-setnexturi-issues-for-upnp-interface.478/
40. [S40] WiiM Forum, stesso thread, pagina 5 (firmware 4.6.517037 + LMS UPnP/DLNA Bridge v2.2.2, gapless passthrough). https://forum.wiimhome.com/threads/gapless-mode-setnexturi-issues-for-upnp-interface.478/page-5
41. [S41] Audio Science Review, thread WiiM Mini pagina 184 ("WiiM UPnP built-in renderer does not support gapless playback"; citazione storica). https://www.audiosciencereview.com/forum/index.php?threads/wiim-mini-streamer.31182/page-184
42. [S42] MusicBee forum, "UPnP 2025 - Continuation of the original UPnP/DLNA plugin" (attivare setNextURI per il gapless). https://www.getmusicbee.com/forum/index.php?topic=42468.120
43. [S43] philippe44/LMS-uPnP, repository GitHub (trasforma player UPnP/DLNA in Squeezebox per LMS). https://github.com/philippe44/LMS-uPnP
44. [S44] mjcumming/wiim, integrazione HA per WiiM/LinkPlay su libreria pywiim. https://github.com/mjcumming/wiim
45. [S45] miracle2k/onkyo-eiscp, repository GitHub (controllo Onkyo via eISCP). https://github.com/miracle2k/onkyo-eiscp
46. [S46] Wikipedia, "Integra Serial Control Protocol". https://en.wikipedia.org/wiki/Integra_Serial_Control_Protocol
47. [S47] Emby community, "DLNA Player disappeared... play on Onkyo AVR" (AVR Onkyo come DLNA player in push). https://emby.media/community/topic/145742-dlna-player-disappeared-not-possible-to-play-on-onkyo-avr-dlna-player/
48. [S48] ljagiello/yamaha-cli, repository GitHub (protocollo YXC, stessa API HTTP/JSON dell'app MusicCast). https://github.com/ljagiello/yamaha-cli
49. [S49] openHAB community, thread "Yamaha musiccast binding" (accendere, settare input, avviare stream). https://community.openhab.org/t/yamaha-musiccast-binding/15060?page=2
50. [S50] Zee Cast guide, "Stream Audio from Phone to WiiM, Denon HEOS & Yamaha..." (DLNA verso streamer). https://zeecast.eslamx.com/guides/stream-lossless-audio-dlna-hi-fi
51. [S51] Node-RED, nodo node-red-contrib-musiccast (YXC-50 con server DLNA Twonky). https://flows.nodered.org/node/node-red-contrib-musiccast
52. [S52] photonixlaser-ux/lyrion-music-skill, skill Alexa per Lyrion Music Server. https://github.com/photonixlaser-ux/lyrion-music-skill
53. [S53] trudenboy/ma-provider-dlna-receiver, plugin Music Assistant (routing verso DLNA/AirPlay/Chromecast). https://github.com/trudenboy/ma-provider-dlna-receiver
54. [S54] HiFi Haven, "BubbleUPnP Server and OpenHome" (OpenHome aggiunto ai renderer UPnP; transcodifica Chromecast). https://hifihaven.org/index.php?threads/bubbleupnp-server-and-openhome.9416/
55. [S55] YAACC docs (playlist OpenHome fino a 1000 tracce). https://tobexyz.github.io/yaacc-code/
56. [S56] Hydrogenaudio, thread "UPnP MediaRenderer output" pagina 21 (Chromecast non sono renderer DLNA; proxy BubbleUPnP). https://hydrogenaudio.org/index.php/topic,98370.500.html
57. [S57] YouTube, Yamaha MusicCast 50 WXO51 (marketing: "Alexa, ask MusicCast to play Favourite 1 in the kitchen"). https://www.youtube.com/watch?v=qvYB45sxcCk
58. [S58] Gladys Assistant, integrazione "Linn & OpenHome". https://gladysassistant.com/docs/integrations/external/linn-openhome/
59. [S59] VLC devel mailing list, patch sperimentale chromecast sout (2014). https://mailman.videolan.org/pipermail/vlc-devel/2014-September/099665.html
60. [S60] pink fish media forum, "Pi based streamer with Google mini control" (skill Alexa per LMS). https://pinkfishmedia.net/forum/threads/pi-based-streamer-with-google-mini-control.238887/

Nota sulle date: dove la fonte non dichiara una data di pubblicazione (repo GitHub, forum, KB) vale la data di consultazione 2026-12-04; le date esplicite sono indicate inline. Le affermazioni sullo stato corrente di repository e progetti valgono per lo stato letto oggi e non prevedono modifiche successive.

# Valutazione del fork Sonos (issue #43): cosa imparare, cosa includere

Data: 2026-12-04. Autore: sessione fable (pane w2Q:p3), su incarico di jf-orchestrator. Solo lettura: nessuna modifica alla checkout condivisa, nessuna azione verso l'esterno. Oggetti del fork letti da FETCH_HEAD; merge di prova in un clone `--shared` sotto `/tmp/jf43/mt` con `git merge-tree --write-tree`.

## 0. Sintesi

Il fork di Tergin87 vale un'inclusione parziale e a stadi, ma il piano del 20/11 va cambiato in tre punti sostanziali.

1. Le quattro divergenze wire (più `WithoutSessionFlag` globale) vanno RIFIUTATE in blocco, non gateate una per una. Sono nate come ipotesi per far funzionare ENQUEUE copiando la vecchia skill Python; lo stesso autore ha poi dimostrato che quella skill non concatena più con traffico byte-identico. Sono codice morto anche nel suo fork, perché agiscono solo sul percorso di fallback, dove la nostra forma standard è già provata.
2. Il cast Sonos NON ha bisogno di alcun layer di identità. Con il cast attivo non parte nessun `AudioPlayer.Play`, quindi non arrivano eventi dal secondo deviceId. `PlaybackDeviceAliases` e `SplitEndpointCompatibility` si eliminano senza ricostruire nulla su JF-918; basta la selezione esplicita del device (il picker dei device visti). JF-918 resta com'è e serve solo il fallback.
3. Esiste un sottoinsieme economico: il solo cast di lancio dietro flag opt-in, senza monitor 12h e senza intercettazione dei transport. Costa M invece di L e porta il valore principale (gli album si concatenano, pausa/riprendi/avanti/indietro nativi funzionano). Va però corretto in quattro punti prima di essere spedibile (budget, offset di ripresa, tipi di item, host unico).

Raccomandazione: procedere per conto nostro subito sui pezzi indipendenti (SpokenNumbers, AlbumResumeEnabled, picker dei device), fare in parallelo UN secondo contatto breve con Tergin87, e legare la spedizione del cast Sonos alla disponibilità di qualcuno con un Era 100 che lo provi. Senza tester il cast si può portare e tenere dietro flag spento, ma non dichiarare funzionante.

## 1. Stato di oggi (verificato meccanicamente)

| Fatto | Valore |
|---|---|
| Fork tip | `5ea6d467` (2026-11-01 19:59 +0100), nessun commit successivo; repo con 0 stelle, 0 fork, issue disattivate, un solo branch `main` |
| Merge-base con il nostro HEAD (`c608722f`) | `23e37898` (v1.0.2.1, 2026-10-23) |
| Commit del fork dal merge-base | 39 (38 di Charles-Henri Ginter, 1 del bot del manifest) |
| Diff del fork dal merge-base | 39 file, +4022 / -59, zero file cancellati, zero modifiche ai `.csproj` (nessuna dipendenza NuGet nuova) |
| Commit di main dal merge-base | 414; 535 file, +89282 / -22316 |
| Tag di main dopo il fork point | 1.0.2.2, 1.1.0.0, 1.1.0.1, 1.1.1.0, 1.1.2.0, 1.2.0.0, 1.3.0.0, 1.3.1.0, 1.4.0.0 (HEAD descrive 1.4.0.0, non 1.3.0.0 come nel brief) |
| Test nuovi del fork | 51 metodi (40 `[Fact]` + 11 `[Theory]` con 86 `[InlineData]`, quindi 126 casi) |
| File toccati da entrambi i lati | 18 |
| File in conflitto nel merge di prova contro main di oggi | 10 |

Conflitti (un hunk ciascuno salvo dove indicato): `AlexaSkillController.cs` (2), `PlaySongIntentHandler.cs`, `config.html`, `ConfigurationController.cs`, `templates/fr-FR.yaml`, `Directory.Build.props`, `README.md`, `build.yaml` (2), `docs/VOICE_COMMANDS_BY_LOCALE.md`, `manifest.json`. In auto-merge testuale: `AlbumPlayService.cs`, `PlayFavoritesIntentHandler.cs`, `PluginConfiguration.cs`, `Registrator.cs`, `model_fr-FR.json`, `PlaybackNearlyFinishedEventHandler.cs`, `ArtistSearch.cs`, `PhoneticSynonymGenerator.cs`.

Le API interne da cui il fork dipende (`QueueContinuationStore.Get`, `QueueContinuationFetcher.FetchNextBatch`, `SessionReferenceCache.TryGet`, `BaseHandler.GetLocalePublic`, `CrossMedia.BuildArtistSongsResponseAsync`, `LocalePrefix`, `AppendDistinct`, `QueryNameFor`) esistono ancora su main con le stesse firme controllate per grep. Il merge NON è stato compilato: l'auto-merge testuale non prova nulla sulla semantica.

Un merge diretto resta fuori discussione. L'auto-merge pulito di `PlaybackNearlyFinishedEventHandler.cs` è anzi il caso pericoloso: porterebbe in silenzio `WithoutSessionFlag` su ogni enqueue di ogni Echo.

## 2. Correzioni al checkpoint del 20/11 e alla charter

Il checkpoint va corretto in cinque punti, due dei quali riguardano cose dette in pubblico.

- Diffstat. Il reale è 39 file, +4022/-59. Il "56 file, +4017/-65" non è riproducibile contro nessun tag. Un diff a due punti contro un main successivo produce cancellazioni fantasma (per esempio `1.0.2.2..fork` dà 51 file e -1380), ed è la spiegazione più probabile dei numeri gonfiati.
- Test. Sono 51 metodi, non 49.
- "Il fork rimuove `CanonicalizeSplitDeviceIdentity` e i `DeviceAliasFunnelTests`" (JF-923 punto 1, ripetuto nei commenti pubblici del 2/11 e del 20/11 come "the funnel tests the fork currently drops"). È falso. Il commit JF-918 (`8940aa62`) non è antenato del fork e `DeviceAliasFunnelTests` non esiste né al merge-base né nel tip del fork: il fork è partito prima e non li ha mai avuti. In un merge i due meccanismi coesisterebbero (il re-keying del fork gira nel controller prima del nostro funnel). Se si ricontatta Tergin87 conviene correggere questa frase, perché gli attribuisce una rimozione che non ha fatto.
- "ArtistCarrierPhrases fixa un NRE latente su `_userDataManager`". Non confermato. Al merge-base `PlayFavoritesIntentHandler` non ha alcun `_userDataManager`; il fork lo AGGIUNGE come parametro opzionale e lo usa con `!` dietro una guardia `!= null`. Nessun NRE preesistente viene corretto.
- Conflitti. Allora risultavano in auto-merge `AlexaSkillController`, `AlbumPlayService` e il modello fr. Oggi `AlexaSkillController`, `PlaySongIntentHandler`, `config.html`, `ConfigurationController` e il template fr-FR confliggono. Le righe fr-FR aggiunte sono 55, non circa 45.

## 3. Ricalibrazione del piano a chunk

| # | Chunk | Stima 20/11 | Stima oggi | Verdetto |
|---|---|---|---|---|
| 1 | SpokenNumbers + sinonimi digit nel catalogo + retry in ArtistSearch | S | S/M | Adottare per primo, con un fix |
| 2 | ArtistCarrierPhrases + gambe PlaySong / PlayFavorites | S | M | Adattare, non cherry-pick; prima misurare se serve ancora |
| 3 | AlbumResumeEnabled | S | S | Adottare |
| 4 | Invocation name a una parola | S, gated | S, gated | Decisione del maintainer; rischio basso |
| 5 | Core Sonos | L | M (tier A) + M + M | Solo tier A, opt-in, con tester |
| 6 | Divergenze wire | evidence-gate | zero lavoro | Rifiutare in blocco |
| 7 | Righe fr-FR | M (mirror su 16 locale) | M (solo fr) | Adottare in fr; il mirror non è dovuto |
| 8 | RecentAlexaDevices (picker dei device visti) | non elencato | S | Adottare, utile anche senza Sonos |

Dettaglio.

**Chunk 1, SpokenNumbers.** `SpokenNumbers.cs` (358 righe) e i suoi test (97 righe) sono file nuovi; le integrazioni in `ArtistSearch.cs` (+40) e `PhoneticSynonymGenerator.cs` (+8) fanno auto-merge. Resta il pezzo più pulito e più utile, e il maintainer ha già detto in pubblico che lo prende. Tre note. Copre solo fr, en e it: nelle altre locale i sinonimi di catalogo usano la grafia inglese, e la conversione delle query usa l'unione delle tre lingue in qualunque locale. I sinonimi di catalogo diventano attivi solo alla successiva catalog sync. C'è un difetto da correggere nel porting (letto nel codice, non eseguito): la sonda in-memory sostituisce la query con la variante a cifre se QUALSIASI artista la contiene come sottostringa (`Contains(variant)`); una query di sola parola-numero ("due", "one", "seven") diventa "2", "1", "7", che è contenuta in "U2" o "Sum 41", e la ricerca prosegue con la cifra al posto del nome. Va richiesto un match su token intero o nome esatto, e la sostituzione va saltata quando la query originale ha già un match.

**Chunk 2, ArtistCarrierPhrases.** L'idea è buona: ricava i carrier dai sample di `PlayArtistSongsIntent` del modello embedded, quindi vale per tutte le 17 locale senza tabelle. Ma main si è mosso proprio qui: `PlaySongIntentHandler` ha +97/-7 dal fork point (JF-940 carrier-noun slots, `StripSongCarrierPhrase`, JF-993) e la gamba confligge. Soprattutto, le due gambe del fork servono `artists[0]` della ricerca senza passare dai nostri gate di serve-path (JF-377, JF-420, il composito `TryArbitrateOrSearchArtistsAsync`): è la classe di auto-play non gateato che abbiamo chiuso più volte. Inoltre JF-684 (PartialNameSynonyms) e JF-965 (righe fr "joue des chansons de X") hanno ridotto il caso d'uso. Prima di investire: una sonda profile-nlu fr-FR su "joue la musique de M83" contro il modello di oggi. Se il misroute esiste ancora, riscrivere la gamba dentro il composito gateato.

**Chunk 3, AlbumResumeEnabled.** Tre righe di logica in `AlbumPlayService` (auto-merge anche dopo il nostro +624/-114) più config. Da decidere due cose nostre: se farne un override per-utente come le altre preferenze, e che il gemello JF-974 (album shuffle) non ne ha bisogno perché non riprende.

**Chunk 4, invocation name a una parola.** Sostituisce la regola "almeno due parole" con "al massimo 50 caratteri" in `ConfigurationController` e `config.html`. L'evidenza è solo sua ("builds and works in the development stage", verificato sulla sua skill). Il rischio certificazione non si applica a una skill self-hosted che resta in development. Rischio reale: un nome che Amazon rifiuta emerge solo all'errore del redeploy SMAPI. Accettabile con un avviso in UI; resta una scelta del maintainer.

**Chunk 7, righe fr-FR.** Sono 55 sample su 7 intent (ShuffleAllOn 5, ShuffleAllOff 6, LoopAllOff 8, MediaInfo 10, AddToQueue 8, PlayNext 10, LoopSongOn 8), nessuna già presente su main, nessuna su intent `AMAZON.*`, e includono già i gemelli wrapper "De + infinito". Il template fr è stato riscritto su main (+1265/-1296), quindi vanno riapplicate a mano nel template e rigenerate, poi passate dalla batteria nlu-verify. Non sono specifiche del Sonos: sono lacune di formulazione naturale del francese, due delle quali provate su device ("répète le titre" finiva su BrowseLibraryIntent; nessuna frase di repeat-off era raggiungibile a voce). Il mirror sulle altre 16 locale chiesto dalla charter non è dovuto: la regola anti-drift riguarda intent e slot, mentre i sample sono per natura specifici della lingua. Più utile chiedersi se it-IT ed en-US hanno le lacune analoghe.

**Chunk 8, RecentAlexaDevices.** Registro in memoria dei device visti dal controller più endpoint `recent-devices` e lista cliccabile in config. Serve al cast, ma risolve anche un attrito che abbiamo già: i DeviceLibraryBindings chiedono di copiare i deviceId dal log.

## 4. Core Sonos

### Come funziona

Dopo che la pipeline ha prodotto la risposta normale, il controller guarda se il device è marcato per il cast e se la risposta contiene un `AudioPlayer.Play` con `ReplaceAll`. In quel caso `SonosQueueCaster` parla SOAP UPnP AVTransport con lo speaker su `http://{host}:1400/MediaRenderer/AVTransport/Control`: legge l'UDN da `device_description.xml` (cache), poi `RemoveAllTracksFromQueue`, `AddURIToQueue` del primo brano con metadati DIDL-Lite, `SetAVTransportURI` su `x-rincon-queue:{UDN}#0`, `Seek TRACK_NR 1`, `Play`. Il resto della coda e le pagine di continuazione vengono accodati in background (timeout complessivo 30 s). La risposta ad Alexa viene svuotata delle direttive e chiusa in silenzio. Se un passo fallisce esce la risposta AudioPlayer originale.

Attorno a questo ci sono tre strati: `SonosPlaybackMonitor` (polling ogni 5 s di `GetTransportInfo` e `GetPositionInfo`, riporta start, progress e stop a Jellyfin; termina dopo 2 minuti di inattività, 6 letture fallite o 12 ore), `SonosTransportControl` (pausa, stop, next, shuffle, repeat, "cosa sta suonando" rivolti alla skill vengono eseguiti sullo speaker; pausa e stop sono riapplicati per circa 8 secondi perché Alexa sul Sonos ripristina la riproduzione a fine interazione), e il mirror di AddToQueue e PlayNext nella coda dello speaker.

Qualità: buona. SOAP scritto a mano con escaping corretto, parsing difensivo, fallimento chiuso, test leggibili (`SonosCastTests`, 274 righe). È ingegneria attenta, come già riconosciuto.

### Difetti da correggere prima di qualunque inclusione

Tutti letti nel codice; nessuno eseguito.

1. **Budget.** Il cast gira DOPO la pipeline, sullo stesso token dei 6 secondi della richiesta, con fino a sei chiamate da 4 s di timeout. Se scatta la cancellazione della richiesta il caster rilancia l'eccezione invece di restituire `false`: il fallback AudioPlayer va perso e l'utente sente "ci ho messo troppo". Serve un budget proprio (ordine di 2 s) che al timeout restituisca la risposta originale.
2. **Primo passo distruttivo.** `RemoveAllTracksFromQueue` svuota la coda dell'utente prima di sapere se il cast riuscirà.
3. **Offset e tipo di item ignorati.** Il cast rifà l'URL dall'itemId e parte sempre da zero: nessun uso di `OffsetInMilliseconds`, nessun filtro sul tipo. Una ripresa a metà capitolo di un audiolibro, un podcast, la rotta a velocità variabile o un token composito verrebbero castati dall'inizio con l'URL statico. Va limitato alla musica oppure va portato l'offset con un `Seek REL_TIME`.
4. **Un solo speaker.** `SonosCastHost` è globale: in una casa con due Sonos tutto finisce su uno. Serve una mappa deviceId verso host, sul modello di `DeviceLibraryBinding`.
5. **Credenziale nella coda.** Gli URL messi in coda portano il `JellyfinToken` dell'utente (`api_key=`) e la coda Sonos è leggibile da qualunque controller in LAN. È la stessa classe di esposizione dei nostri URL AudioPlayer, ma più persistente. Su main esiste ora `StreamProxyController` (assente al fork point): è il candidato per URL senza credenziale Jellyfin.
6. **Ciclo di vita.** I tre servizi sono singleton non `IDisposable` con `Task.Run` orfani; il monitor tiene un `SessionInfo` per ore. Resta valido l'obbligo di un hosted service, ma solo se il monitor entra.
7. **Coda lunga.** 30 s totali per accodare un `AddURIToQueue` alla volta; una playlist grande viene troncata con un solo warning nel log.
8. **Stato nostro stantio.** Dopo un cast il `DeviceQueueManager` e il ledger dicono "in riproduzione" ma non arriverà mai nessun evento; i gate dei transport flat vanno protetti con un discriminatore (già previsto da JF-923 punto 6).

### Cosa cambia rispetto al piano del 20/11

L'obbligo "ricostruire il re-keying sul funnel JF-918" sparisce. Nel fork l'identità serve a due cose: far arrivare gli eventi AudioPlayer alla coda giusta (cosa che JF-918 fa già, confermato dai log del reporter) e IMPARARE quali device sono speaker split, per poi castarli. Ma con il cast attivo non parte nessun `AudioPlayer.Play`, quindi non arrivano eventi dal secondo deviceId, e le richieste vocali arrivano sempre dall'endpoint voce. Il cast ha bisogno di una sola informazione: "questo deviceId voce è un Sonos da castare verso questo host". È configurazione esplicita, e il picker la rende un clic. `PlaybackDeviceAliases` (167 righe + 205 di test), `SplitEndpointCompatibility` (184 + 172) e `SplitEndpointDeviceIds` si cancellano senza sostituti: circa 730 righe in meno da portare e nessuna collisione di design.

Una cautela operativa: i deviceId Alexa sono legati alla skill, e la nostra skill viene ricreata quando la config si azzera, quindi i device configurati a mano vanno riselezionati dopo un wipe. Nel thread compare infatti un terzo deviceId (`AMA3CXNW…`) dopo che Tergin87 è passato alla skill del suo fork. Che la causa sia quella è una mia inferenza, non un fatto verificato.

### Sottoinsieme economico

| Tier | Contenuto | Cosa si ottiene | Stima |
|---|---|---|---|
| A | Caster + routing + cast di lancio, flag opt-in spento di default, mappa device verso host, budget proprio, solo musica | Album, artisti e playlist si concatenano nativamente; "Alexa, pausa / riprendi / avanti / indietro" funzionano perché li gestisce lo speaker | M |
| B | Transport e "cosa sta suonando" rivolti alla skill, AddToQueue e PlayNext sulla coda dello speaker, protezione del LaunchRequest | I comandi "chiedi a X di ..." funzionano durante il cast | M |
| C | Monitor come hosted service | Dashboard Jellyfin, play count, posizioni di ripresa | M |

Il tier A porta la gran parte del valore: è esattamente il sintomo dell'issue. Quello che si perde senza B e C va dichiarato: nessun report a Jellyfin (niente play count né ripresa album aggiornata), i comandi rivolti alla skill rispondono "non sta suonando niente", e un "Alexa, apri X" durante la riproduzione rilancia l'ultimo item sostituendo la coda.

Il tier B non richiede il monitor. Nel fork il segnale "sullo speaker sta suonando roba nostra" è `IsFollowing` del monitor; lo sostituisce una sonda a richiesta (`GetPositionInfo`, e l'URI della traccia punta al nostro `/Audio/{guid}/`): due chiamate LAN invece di un loop di 12 ore.

Il vincolo vero non è il costo ma la verifica. Dai documenti di progetto il maintainer prova su device solo it-IT ed en-US e non risulta un Sonos in casa (assunzione mia, da confermare). Il codice del fork è stato provato dall'autore il 2026-11-01, ma un porting cambia l'integrazione, e la storia di questo issue è proprio un comportamento Sonos/Amazon cambiato senza preavviso a luglio 2026. Un flag spento di default azzera il rischio per chi non ha un Sonos; non autorizza a dire che funziona.

## 5. Le divergenze wire

Le quattro divergenze stanno in `Alexa/Playback/SplitEndpointCompatibility.cs` (`Apply`, chiamato dal controller sulla risposta in uscita per i device "imparati"); la quinta è globale.

| # | Divergenza | Dove | Ambito | Verdetto |
|---|---|---|---|---|
| a | `shouldEndSession` omesso sulle risposte di play | `Apply`, ultima riga | device imparati | Rifiutare |
| b | Token in formato "N" (32 cifre) invece del GUID con trattini, con traduzione ai bordi | `ToWireToken`, `NormalizeInboundTokens` (quest'ultima gira per TUTTI i device) | device imparati in uscita, tutti in ingresso | Rifiutare |
| c | URL `/Audio/{id}/universal?...&AudioCodec=mp3` invece di `/stream?static=true` | `ToUniversalUrl` | device imparati | Rifiutare |
| d | Metadati senza `backgroundImage` | `Apply` | device imparati | Rifiutare |
| e | `WithoutSessionFlag`: `shouldEndSession` omesso su OGNI enqueue di `PlaybackNearlyFinished`, con i pin riscritti da `Assert.True` a `Assert.Null` | `PlaybackNearlyFinishedEventHandler.cs` (due return), `PostPlayHandlerTests.cs`, `GaplessPlaybackTests.cs` | tutti i device, Echo inclusi | Rifiutare |

Perché l'evidenza del thread basta, e nel senso opposto a quello atteso. Le divergenze sono entrate nella notte del 31/10 (`47687786` alle 00:49 e `b304ff91` alle 01:49, ora locale) con questa motivazione nei commenti del codice: la skill Python che le usava concatenava i brani su quello speaker. Lo stesso giorno alle 18:32Z Tergin87 ha scritto di aver rifatto il test di controllo con la skill Python: non concatena più nemmeno lei, con richieste e risposte byte-identiche, e la forma dello stream (M4A diretto o MP3 transcodificato) non fa differenza. La premessa di tutte e cinque è quindi smentita dall'autore stesso. Non rendono funzionante ENQUEUE su quello speaker, e niente altro lo fa.

Nel fork sono inoltre inerti: `Apply` gira solo quando il cast NON è riuscito, cioè sul fallback, dove serve soltanto che parta la prima traccia. Che la prima traccia parta con la nostra forma standard è il primo fatto dell'issue (plugin 1.0.2.1, "the first track plays correctly").

Per nessuna serve quindi una prova su un nostro Echo: la prova servirebbe per adottarle, e non c'è motivo di adottarle. Per (e), `null` su una risposta a evento resta dentro il nostro contratto documentato (mai `false`), ma oggi main fissa `true` (`PostPlayHandlerTests.cs` righe 464 e 736) e cambiarlo su tutti gli Echo senza un beneficio dimostrato è un rischio gratuito. Le divergenze (b) e (c) andrebbero poi contro due nostre regole scritte: la disciplina dei token (`StreamTokenCodec`) e il gotcha su Content-Type e Range degli endpoint di stream.

Il limite di questa conclusione: si fonda sulla dichiarazione di Tergin87, non su traffico catturato da noi. È però la stessa fonte che giustificava le divergenze, e la dichiarazione successiva supera la precedente.

## 6. Licenza e attribuzione

Il nostro `LICENSE` e quello del fork sono lo stesso file byte per byte (md5 `1ebbd3e3…`): GPL-3.0. GitHub riporta GPL-3.0 per il fork. Nessun CLA, nessun CONTRIBUTING, nessun header di copyright nei sorgenti di entrambi i lati.

Implicazioni, da lettore della licenza e non da avvocato.

- Possiamo incorporare il suo codice senza il suo consenso e senza collaborazione. La GPLv3 lo consente espressamente, a condizione che il risultato resti GPLv3, cosa già vera.
- Va conservata l'attribuzione. In pratica: cherry-pick che preservano l'autore git dove il commit si applica quasi intatto; `Co-authored-by` o una riga "portato da Tergin87/jellyfin-alexa-plugin@<sha>" dove il codice viene riscritto; una menzione nel changelog e nel README. La sezione 5 chiede che le modifiche siano segnalate come tali con una data, e la storia git lo soddisfa.
- Abbiamo un impegno pubblico da onorare: nel commento del 20/11 il maintainer ha scritto che la sua storia dei commit resta sua, tramite PR o tramite patch riapplicate con attribuzione. Vale anche se non risponde.
- Da parte sua esiste un'offerta esplicita e mai ritirata (31/10: "I'd be glad to open a PR or help adapt it"; 1/11: "I'll ... open the PR against your main with the Sonos work split from the unrelated bits"). Procedere per conto nostro è coerente con ciò che ha detto di volere.
- Il suo copyright sui pezzi adottati si aggiunge a quello degli altri autori: un futuro cambio di licenza richiederebbe anche il suo assenso. Non cambia nulla in pratica, il progetto è già vincolato dall'upstream originale.
- I cherry-pick portano nella nostra storia il suo nome e la sua email di commit, già pubblici nel suo repo.

Una nota a margine: il fork mantiene lo stesso GUID di plugin (`c5df7de0-…`) con un proprio manifest, e sia lui sia noi abbiamo pubblicato una 1.1.0.1. Sono due build diverse con stesso GUID e stessa versione. L'impatto è minimo (6 download totali della sua release), ma chi avesse entrambi i repository configurati vedrebbe una collisione.

## 7. Raccomandazione finale

### Adottare (cherry-pick con attribuzione, poi adattare)

1. **SpokenNumbers + sinonimi digit + retry in ArtistSearch**, con il fix sulla sostituzione per sottostringa. S/M.
2. **AlbumResumeEnabled.** S.
3. **RecentAlexaDevices e il picker.** S.
4. **Righe fr-FR di formulazione naturale**, riapplicate sul template di oggi, con nlu-verify. M.

### Adattare (riscrivere sulla nostra architettura, con credito)

5. **Cast Sonos tier A**, dietro flag opt-in spento di default, con mappa device verso host, budget proprio, limitazione alla musica (o offset portato), senza `PlaybackDeviceAliases` né `SplitEndpointCompatibility`. M. Spedibile come "funzionante" solo con la conferma di un tester su device.
6. **Tier B** con sonda a richiesta al posto di `IsFollowing`. M. Solo dopo il tier A provato.
7. **Gamba artist-carrier in PlaySong**, solo se una sonda profile-nlu mostra che il misroute esiste ancora, e dentro il composito gateato. M.

### Decisione del maintainer

8. **Invocation name a una parola.** S. Io lo prenderei con un avviso in UI.

### Rifiutare

- `SplitEndpointCompatibility` intero (le quattro divergenze) e `WithoutSessionFlag` con i pin riscritti.
- `PlaybackDeviceAliases` e `SplitEndpointDeviceIds`: JF-918 copre il fallback e il cast non ne ha bisogno.
- La gamba PlayFavorites così com'è (serve `artists[0]` senza gate su uno slot username a testo libero).
- **Tier C (monitor 12h)** per ora: è il pezzo più invasivo sul ciclo di vita e porta il beneficio meno legato al sintomo. Si rivaluta se il tier A trova utenti.
- Version bump, manifest, README e badge del fork.

### Ordine di staging

1 (SpokenNumbers), poi 2 e 3 insieme (config e picker, che preparano anche il cast), poi 4 (fr-FR), poi 5 (cast tier A dietro flag), poi 6. I punti da 1 a 4 non dipendono né da Tergin87 né da un Sonos e migliorano il prodotto per tutti.

### Secondo contatto con Tergin87

Sì, uno solo, breve, e non bloccante. Tre ragioni: serve un tester con un Era 100 e lui è l'unico noto (l'issue non ha altri partecipanti né reazioni, e non esistono altre issue Sonos); va corretta la frase sui funnel test "rimossi"; e possiamo alleggerirgli la richiesta, dato che le divergenze wire e il rebuild dell'identità non servono più. Il messaggio dovrebbe dire che procediamo comunque con i pezzi indipendenti a suo nome, e chiedere una cosa sola: se è disposto a provare una dev build del cast sul suo speaker. Il silenzio di oltre un mese e l'assenza di attività pubblica recente sul suo account fanno pensare che la risposta possa non arrivare; per questo i punti da 1 a 4 non devono aspettarla. Se dopo un paio di settimane non risponde, il tier A può comunque essere portato e lasciato spento di default, dichiarato sperimentale e non verificato da noi, oppure parcheggiato.

## 8. Cosa impariamo, a prescindere dal codice

- Sugli speaker Sonos con Alexa integrato il percorso AudioPlayer per le code è morto da luglio 2026: ENQUEUE accettato e mai riprodotto, e `PlaybackFinished` non può portare `Play` (già assorbito con il revert di JF-920). L'unica strada è la coda nativa dello speaker.
- Durante la riproduzione dalla coda nativa il contesto AudioPlayer nelle richieste vocali è inaffidabile (STOPPED senza token).
- Alexa sul Sonos mette in pausa la coda durante un'interazione e la ripristina alla fine, annullando una pausa o uno stop inviati nel frattempo.
- `EnqueueAsNext` di Sonos conta solo in modalità shuffle; in ordine normale la posizione di inserimento va data esplicitamente.
- In fr-FR mancano formulazioni quotidiane per shuffle, repeat e coda, e un "demande à X de mettre en pause" può arrivare come `LaunchRequest`. Sono lacune del modello che valgono anche sugli Echo.
- Derivare i carrier dai sample del modello embedded (ArtistCarrierPhrases) è una tecnica riusabile per altri recuperi lato handler.

## 9. Verificato e non verificato

Verificato eseguendo comandi in questa sessione: merge-base, conteggi dei commit, diffstat, file cancellati, modifiche ai csproj, numero di test, elenco e numero dei conflitti, ancestry di JF-918, assenza di `DeviceAliasFunnelTests` nel fork e al merge-base, righe fr-FR per intent e assenza su main, identità dei LICENSE, statistiche e release del repo fork, contenuto completo dell'issue #43 con i 13 commenti, firme delle API su main, pin `ShouldEndSession` su main.

Letto nel codice ma non eseguito: i difetti del cast (budget, offset, tipo di item, host unico, coda lunga, ciclo di vita), il difetto di sottostringa in SpokenNumbers, l'assenza di gate nelle gambe PlaySong e PlayFavorites, l'inerzia delle divergenze wire sul percorso di cast.

Inferenze: che il cast non richieda identità (deriva dal fatto che non emette `AudioPlayer.Play`, non da una prova su device); la causa del terzo deviceId; l'assenza di un Sonos presso il maintainer; l'origine dei numeri del checkpoint.

Non fatto: compilazione del merge, esecuzione dei test del fork, qualunque prova live, qualunque sonda NLU.

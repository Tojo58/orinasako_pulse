# Orinasako Pulse — API locale v2

Cette page décrit l'interface **locale** de Orinasako Pulse : un pipe nommé Windows, accessible uniquement depuis la machine où le service tourne. Elle est normative pour tout client local (CLI Pulse, applications comme Media). Le protocole **distant** (serveur HTTPS) est décrit séparément dans [protocol.md](protocol.md) et [openapi.yaml](openapi.yaml).

Le service n'ouvre aucun port TCP ou HTTP en écoute. Les clients locaux se connectent au pipe ; le service ne se connecte à un serveur distant que par des requêtes sortantes, configurées explicitement.

## Transport

- **Nom du pipe** : `\\.\pipe\orinasako-pulse.v2` (constante `PulseProtocol.PipeName`).
- **Accès** : ACL `D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;AU)`. SYSTEM et les administrateurs ont tous les droits ; tout utilisateur authentifié peut lire et écrire sur le pipe. Les clients distants sont refusés par le système.
- **Autorisation** : certaines opérations exigent un administrateur élevé (voir [Opérations](#opérations)). Le service vérifie l'appartenance au groupe Administrateurs et l'élévation du processus client ; sinon il répond `access.administrator_required`.
- **Une requête par connexion** : le client ouvre un pipe, envoie une requête, lit la réponse, puis ferme le pipe. Le service ferme le pipe après la réponse.
- **Exception `watch`** : la connexion reste ouverte. Le service écrit une trame par événement jusqu'à ce que le client ferme le pipe. Au plus 8 abonnements continus sont ouverts en même temps.

## Trames

Chaque message (requête ou réponse) est une trame :

| Champ | Taille | Contenu |
|---|---|---|
| Longueur | 4 octets | Entier signé, **little-endian**, nombre d'octets du JSON |
| Charge | N octets | JSON UTF-8 |

- Taille maximale de la charge : **1 048 576 octets** (1 MiB), dans les deux sens. Une longueur nulle, négative ou supérieure est refusée.
- Si le service refuse une trame, ou si le client ferme la connexion avant la fin de la requête, **le service ferme le pipe sans répondre**. Le client doit traiter cette fin de flux comme « service indisponible ou requête rejetée », pas comme une réponse valide.
- Les champs JSON sont en `camelCase`. Les énumérations sont sérialisées en `camelCase` (par exemple `fileWatchStatus`). Les champs nuls ou absents ne sont pas écrits pour certains types.

## Enveloppe de requête

| Champ | Type | Obligatoire | Rôle |
|---|---|---|---|
| `contractMajor` | entier | oui | Doit valoir `2`. |
| `contractMinor` | entier | oui | Information. Le service n'exige pas de minimum. |
| `requestId` | chaîne, ≤ 80 caractères | oui | Identifiant choisi par le client, renvoyé dans la réponse. |
| `operation` | chaîne (voir [Opérations](#opérations)) | oui | Opération demandée. |
| `deviceId` | chaîne | selon l'opération | Identifiant de disque (`Diagnostics`). |
| `path` | chaîne | selon l'opération | Chemin local (`ResolvePath`). |
| `force` | booléen | non | Force un nouvel inventaire (`Refresh`). |
| `waitSeconds` | entier | non | Durée d'attente bornée (`Subscribe`). |
| `logLines` | entier | non | Nombre de lignes de journal (`Logs`). |
| `fileWatch` | objet | selon l'opération | Paramètres de surveillance de fichiers, voir ci-dessous. |

Champs `serverUrl`, `enrollmentCode`, `connectionId`, `systemCategories` et `allowStorage` : utilisés par les opérations de connexion distante uniquement.

### Objet `fileWatch`

| Champ | Type | Rôle |
|---|---|---|
| `consumer` | chaîne (`[a-zA-Z0-9_.-]{1,64}`) | Identifiant de l'application cliente. Obligatoire. |
| `roots` | liste de chemins (≤ 32) | Racines à enregistrer (`FileWatchConfigure`). |
| `root` | chemin | Racine ciblée. |
| `revision` | entier ≥ 0 | Révision d'inventaire (`FileInventoryPage`). |
| `offset` | entier 0..`MaxEntries` | Décalage de pagination (`FileInventoryPage`). |
| `cursor` | entier ≥ 0 | Curseur du journal (`FileChanges`). |

## Enveloppe de réponse

| Champ | Type | Rôle |
|---|---|---|
| `contractMajor`, `contractMinor` | entiers | Version du service. |
| `requestId` | chaîne | Identique à la requête. |
| `ok` | booléen | `true` si l'opération a réussi. |
| `errorCode` | chaîne ou nul | Code stable, voir [Codes d'erreur](#codes-derreur). |
| `error` | chaîne ou nul | Message lisible, à ne pas analyser. |
| `payload` | objet, liste ou nul | Résultat de l'opération si `ok` vaut `true`. |

## Version

- Le service refuse toute requête dont `contractMajor` ne vaut pas `2`, avec `protocol.incompatible_major`.
- Une version majeure change les contrats de façon incompatible. Une version mineure n'ajoute que des champs ou opérations optionnels.
- Un client doit vérifier `contractMajor` de la réponse et refuser de fonctionner si la majeure diffère.

## Opérations

Les types cités sont définis dans `Orinasako.Pulse.Contracts`.

Les opérations sensibles (toutes sauf `status`, `inventory`, `diagnostics`, `resolvePath`, `subscribe` et `watch`) sont accessibles à l’utilisateur actif de la session Windows et aux administrateurs élevés ; les autres comptes locaux sont refusés. La CLI `pulse` demande elle-même l’élévation pour ses commandes administratives. Le moniteur du service ne transmet aucun nom de fichier : il marque seulement un dossier à réanalyser.

| Opération | Entrées | Charge `payload` | Accès |
|---|---|---|---|
| `status` | aucune | `OrinasakoPulseStatus` : version du service, état `ready`, dernier inventaire, dernière erreur | tout appelant local |
| `inventory` | aucune | `PulseSnapshot` : disques, volumes, diagnostics | tout appelant local |
| `diagnostics` | `deviceId` | `PulseDisk` du disque demandé ; `device.not_found` s'il n'est pas dans l'inventaire le plus récent | tout appelant local |
| `resolvePath` | `path` | `ResolvedStoragePath` : `requestedPath`, `isNetwork`, `physicalDiskIds`, `volumeIds`, `diagnostic` | tout appelant local |
| `watch` | aucune | flux continu : une première trame avec `payload` nul quand l'abonnement est actif, puis une trame `PulseChange` par événement, sans perte ni délai | tout appelant local |
| `subscribe` | `waitSeconds` (1–60, défaut 30) | compatibilité : `PulseChange` si un événement arrive, sinon `payload` nul après le délai ; préférer `watch` | tout appelant local |
| `refresh` | `force` | `PulseSnapshot` après un nouvel inventaire | utilisateur actif ou administrateur |
| `systemReport` | aucune | `SystemReport` : inventaire de stockage et télémétrie système | utilisateur actif ou administrateur |
| `logs` | `logLines` (défaut 50) | liste des dernières lignes du journal du service | utilisateur actif ou administrateur |
| `connect` | `serverUrl`, `enrollmentCode`, `systemCategories`, `allowStorage` | `RemoteConnectionInfo` | utilisateur actif ou administrateur |
| `connectionsList` | aucune | liste des connexions distantes | utilisateur actif ou administrateur |
| `disconnect` | `connectionId` | `PulseControlResult` | utilisateur actif ou administrateur |
| `sync` | aucune | résultat de synchronisation distante | utilisateur actif ou administrateur |
| `fileWatchConfigure` | `fileWatch.consumer`, `fileWatch.roots` | `true` | utilisateur actif ou administrateur |
| `fileWatchStatus` | `fileWatch.consumer` | liste de `FileWatchStatus` (racine, révision, complet, curseur, hors ligne) | utilisateur actif ou administrateur |
| `fileInventoryPage` | `fileWatch.consumer`, `root`, `revision`, `offset` | `FileInventoryPage` : statut, entrées, `nextOffset` (nul en fin) | utilisateur actif ou administrateur |
| `fileChanges` | `fileWatch.consumer`, `root`, `cursor` | `FileChangePage` : curseur, `resetRequired`, changements | utilisateur actif ou administrateur |
| `fileWatchRefresh` | `fileWatch.consumer`, `root` | `true` | utilisateur actif ou administrateur |
| `fileWatchPauseVolume` | `fileWatch.consumer`, `root` (lecteur entier, ex. `D:\`) | `true` après pause de 60 s | utilisateur actif ou administrateur |
| `storageMarkerWrite` | `path` (racine `X:\` d'un support amovible) ; `marker` : `name` (fichier caché `.` suivi de minuscules, chiffres et tirets) et `content` (512 octets UTF-8 au maximum) | `true` si le fichier caché a été écrit ; écriture atomique, attribut caché et lecture seule | utilisateur actif ou administrateur |
| `directories` | `path` (dossier absolu) | liste des sous-dossiers directs, chemins complets, triés, 300 au maximum ; listée avec les droits de l'utilisateur actif | utilisateur actif ou administrateur |
| `entries` | `path` (dossier absolu) | `DirectoryEntryPage` : chemin, entrées directes (dossiers d'abord, puis fichiers, triés par nom) avec nom, chemin complet, taille (0 pour un dossier), date de création et de modification ; `truncated` quand plus de 1 000 entrées existent ; listée avec les droits de l'utilisateur actif | utilisateur actif ou administrateur |

Remarques :

- `entries` répond `path.not_found` quand le dossier n'existe pas pour l'utilisateur actif ; un dossier vide répond une liste vide. Les deux cas ne doivent jamais être confondus côté client.
- `inventory` répond `inventory.not_ready` tant que le premier inventaire n'est pas terminé.
- `watch` envoie d'abord `payload` nul : le client lit alors l'état courant (`inventory`, `fileChanges`), puis applique les événements suivants. Si le client ne lit pas assez vite, le service envoie `subscribe.overflow` et ferme le flux ; le client se reconnecte et relit l'état. Au-delà de 8 flux ouverts, le service répond `subscribe.capacity_reached`.
- `subscribe` répond `ok: true` avec `payload` nul quand le délai expire sans événement ; ce n'est pas une erreur. Les événements survenus entre deux appels ne sont pas conservés.
- Une opération administrateur demandée sans droits répond `access.administrator_required` et ne s'exécute pas.

## Codes d'erreur

| Code | Sens |
|---|---|
| `request.invalid_json` | Le JSON de la requête est invalide. |
| `request.invalid` | Enveloppe incomplète (`requestId` absent ou trop long). |
| `request.invalid_argument` | Un argument n'est pas valide pour l'opération. Le message décrit le problème. |
| `request.unsupported_operation` | Opération inconnue. |
| `protocol.incompatible_major` | `contractMajor` différent de `2`. |
| `access.administrator_required` | Opération réservée à l’utilisateur actif de la session ou à un administrateur élevé. |
| `inventory.not_ready` | Premier inventaire pas encore terminé. |
| `device.not_found` | Disque demandé inconnu. |
| `session.unavailable` | Aucune session utilisateur active ne peut exécuter la lecture demandée (`directories`). Le client doit afficher l'indisponibilité, jamais une liste vide. |
| `path.not_found` | Le dossier demandé n'existe pas pour l'utilisateur actif (`entries`). Distinct d'un dossier vide. |
| `service.operation_failed` | Erreur interne du service. Le détail est dans le journal, jamais dans la réponse. |

Les messages d'erreur ne contiennent jamais de jetons, de codes d'enrôlement, de numéros de série bruts ni de chemins Windows.

## Identité de stockage (`storageIdentity`)

Le champ optionnel `storageIdentity` de `PulseDisk` (protocole mineur 1) décrit les identifiants qui aident à reconnaître un support. Il ne contient que des pseudonymes calculés par machine : une clé HMAC locale, protégée par DPAPI, est combinée à chaque valeur brute. Un même support n'a donc pas le même pseudonyme sur deux machines, et aucun numéro de série, GUID ou identifiant USB brut n'est exposé.

| Champ | Contenu |
|---|---|
| `partitionStyle` | `raw`, `gpt` ou `mbr`, tel que signalé par Windows Storage. |
| `diskSignatureId` | Pseudonyme de la signature de disque MBR ou du GUID de disque GPT. |
| `partitionCount` et `partitionIds` | Nombre de partitions et pseudonyme de chacune (GUID GPT, ou signature et géométrie MBR). |
| `usbInstanceId` et `usbInstanceGenerated` | Pseudonyme du numéro de série de l'instance USB. Quand Windows génère l'identifiant à partir du port, `usbInstanceGenerated` vaut `true` et aucun pseudonyme n'est produit. |
| `serialTrust` | `reported`, `placeholder` (numéro factice) ou `missing`. |
| `identifiers` | Identifiants du descripteur de stockage (type, association, pseudonyme) et identifiant unique Windows. |

Chaque `Metric` indique sa source ou son indisponibilité : une absence n'est jamais interprétée comme une valeur saine ou fiable. Un pseudonyme isolé ne désigne pas un support de façon durable : un client doit combiner plusieurs signaux et ne doit pas se fier à un numéro de série reporté comme `placeholder` ou apparaissant sur plusieurs supports. Le chemin distant n'envoie jamais ce champ.

## Écriture de marqueur (`storageMarkerWrite`)

Seule opération qui écrit sur un support. Elle refuse toute racine qui n'est pas celle d'un volume amovible présent dans l'inventaire (`storage.not_removable`), tout nom hors du format autorisé ou tout contenu hors limite (`request.invalid` ou `storage.marker_refused`), et ne lit, ne liste, ne renomme ni ne supprime aucun autre fichier. Un fichier existant du même nom est remplacé ; un lien à cet emplacement est refusé. Le contenu est fourni par le client et n'est jamais journalisé.

## Règles pour les clients

- Envoyer `contractMajor: 2` et un `requestId` unique par requête.
- Ouvrir un pipe par requête, lire une seule réponse, puis fermer.
- Traiter une fin de flux sans réponse comme une indisponibilité, avec nouvel essai borné.
- Vérifier que `requestId` et `contractMajor` de la réponse correspondent.
- Ne pas dépendre de l'ordre numérique des énumérations : utiliser les noms.
- Respecter le délai : le client doit annuler sa propre attente, le service ne l'impose pas.

## Exemples

Les exemples proviennent de la sérialisation réelle des contrats (`PulseContractJson`). Dans une requête, un champ absent prend sa valeur par défaut (`null`, `false` ou `0`) ; seuls `contractMajor`, `contractMinor`, `requestId` et `operation` sont obligatoires. Les dates suivent ISO 8601 avec décalage.

### Cadrage d'une trame

La requête `status` ci-dessous fait **81 octets** en UTF-8. Le client écrit `81` en int32 little-endian (`51 00 00 00`), puis les 81 octets de JSON :

```json
{"contractMajor":2,"contractMinor":0,"requestId":"req-0001","operation":"status"}
```

### status

Requête :

```json
{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0001", "operation": "status" }
```

Réponse :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0001", "ok": true, "errorCode": null, "error": null,
  "payload": {
    "serviceVersion": "2.2.0", "contractMajor": 2, "contractMinor": 0, "ready": true,
    "startedAt": "2026-12-01T09:30:00+00:00", "lastInventoryAt": "2026-12-01T09:30:00+00:00", "lastError": null
  }
}
```

### inventory

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0009", "operation": "inventory" }`

Réponse (un disque est décrit par `PulseDisk` dans `PulseContracts.cs` ; le tableau `disks` est vide ici pour la lisibilité) :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0009", "ok": true, "errorCode": null, "error": null,
  "payload": {
    "contractMajor": 2, "contractMinor": 0, "observedAt": "2026-12-01T09:30:00+00:00",
    "disks": [],
    "volumes": [
      {
        "id": "vol-1", "label": "Films", "fileSystem": "NTFS", "kind": "local",
        "mountPoints": ["D:\\"],
        "capacityBytes": { "status": "available", "value": 2000000000000, "source": "windows-volume" },
        "freeBytes": { "status": "available", "value": 800000000000, "source": "windows-volume" },
        "usedBytes": { "status": "available", "value": 1200000000000, "source": "windows-volume" },
        "physicalDiskIds": ["disk-1"],
        "diagnostic": null
      }
    ],
    "diagnostics": [
      { "code": "smart.unsupported", "message": "No health protocol is exposed by the device driver.", "source": "smart", "observedAt": "2026-12-01T09:30:00+00:00" }
    ]
  }
}
```

Un volume `kind: "network"` (lecteur réseau mappé) porte en plus `remoteName`, le chemin UNC du partage (par exemple `\\nas\films`). Les lecteurs mappés n'existent que dans la session de l'utilisateur ; le service lit donc leur capacité par un processus lancé dans cette session. `remoteName` n'est jamais envoyé à un serveur distant.

Une métrique (`Metric`) a toujours la forme `{ status, source, value, detail }`. Si `status` vaut `available`, `value` est renseigné ; sinon `value` est `null` et `detail` explique pourquoi :

```json
{ "status": "unavailable", "value": null, "source": "windows-volume", "detail": "Volume non lisible sans droits suffisants." }
```

### resolvePath

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0008", "operation": "resolvePath", "path": "D:\\Films" }`

Réponse :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0008", "ok": true, "errorCode": null, "error": null,
  "payload": { "requestedPath": "D:\\Films", "isNetwork": false, "physicalDiskIds": ["disk-1"], "volumeIds": ["vol-1"], "diagnostic": null }
}
```

### diagnostics

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0007", "operation": "diagnostics", "deviceId": "disk-1" }`

En cas de succès, la charge est un `PulseDisk` complet. Si le disque n'est pas dans l'inventaire le plus récent :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0007", "ok": false,
  "errorCode": "device.not_found", "error": "The requested device is not in the latest inventory.", "payload": null
}
```

### watch

Requête : `{ "contractMajor": 2, "contractMinor": 3, "requestId": "req-0011", "operation": "watch" }`

Première trame, dès que l'abonnement est actif :

```json
{ "contractMajor": 2, "contractMinor": 3, "requestId": "req-0011", "ok": true, "errorCode": null, "error": null, "payload": null }
```

Trames suivantes, une par événement, sur la même connexion :

```json
{
  "contractMajor": 2, "contractMinor": 3, "requestId": "req-0011", "ok": true, "errorCode": null, "error": null,
  "payload": { "kind": "deviceArrived", "deviceId": "disk-2", "previousHealth": null, "currentHealth": "healthy", "occurredAt": "2026-12-01T09:31:00+00:00" }
}
```

Fin forcée quand le client a pris trop de retard :

```json
{ "contractMajor": 2, "contractMinor": 3, "requestId": "req-0011", "ok": false, "errorCode": "subscribe.overflow", "error": "The subscriber fell behind; reconnect and resynchronize.", "payload": null }
```

### subscribe

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0002", "operation": "subscribe", "waitSeconds": 30 }`

Réponse sans événement pendant le délai : `ok` vaut `true` et `payload` est `null`. Ce n'est pas une erreur, il faut relancer une demande.

```json
{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0002", "ok": true, "errorCode": null, "error": null, "payload": null }
```

Réponse avec un événement :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0002", "ok": true, "errorCode": null, "error": null,
  "payload": { "kind": "healthChanged", "deviceId": "disk-1", "previousHealth": "healthy", "currentHealth": "degraded", "occurredAt": "2026-12-01T09:30:00+00:00" }
}
```

### refresh

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0010", "operation": "refresh", "force": true }`

Réponse : un `PulseSnapshot`, identique au format de `inventory`. Opération réservée aux administrateurs élevés.

### directories

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0003", "operation": "directories", "path": "D:\\Films" }`

Réponse :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0003", "ok": true, "errorCode": null, "error": null,
  "payload": ["D:\\Films\\Action", "D:\\Films\\Docs"]
}
```

### entries

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0004", "operation": "entries", "path": "D:\\Films" }`

Réponse :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0004", "ok": true, "errorCode": null, "error": null,
  "payload": { "path": "D:\\Films", "entries": [
    { "name": "Action", "path": "D:\\Films\\Action", "directory": true, "sizeBytes": 0, "createdAt": "2026-01-02T03:04:05.1234567+00:00", "modifiedAt": "2026-01-02T03:04:05.1234567+00:00" }
  ], "truncated": false }
}
```

### fileWatchConfigure

Requête :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0004", "operation": "fileWatchConfigure",
  "fileWatch": { "consumer": "orinasako.media.catalogues", "roots": ["D:\\Films", "E:\\Archives"] }
}
```

Réponse : `"payload": true`.

### fileWatchStatus

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0010", "operation": "fileWatchStatus", "fileWatch": { "consumer": "orinasako.media.catalogues" } }`

Réponse :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0010", "ok": true, "errorCode": null, "error": null,
  "payload": [
    { "root": "D:\\Films", "revision": 12, "complete": true, "observedAt": "2026-12-01T09:30:00+00:00", "cursor": 340, "offline": false }
  ]
}
```

### fileInventoryPage

Requête :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0005", "operation": "fileInventoryPage",
  "fileWatch": { "consumer": "orinasako.media.catalogues", "root": "D:\\Films", "revision": 12, "offset": 0 }
}
```

Réponse. Si `nextOffset` vaut `null`, c'est la dernière page ; sinon, relancer avec `offset` égal à cette valeur :

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0005", "ok": true, "errorCode": null, "error": null,
  "payload": {
    "status": { "root": "D:\\Films", "revision": 12, "complete": true, "observedAt": "2026-12-01T09:30:00+00:00", "cursor": 340, "offline": false },
    "entries": [
      { "path": "D:\\Films\\film.mkv", "directory": false, "sizeBytes": 4123456789, "modifiedAt": "2026-12-01T09:30:00+00:00", "identity": null, "journalReference": null }
    ],
    "nextOffset": null
  }
}
```

### fileChanges

Requête : `{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0006", "operation": "fileChanges", "fileWatch": { "consumer": "orinasako.media.catalogues", "root": "D:\\Films", "cursor": 340 } }`

Réponse. Si `resetRequired` vaut `true`, le curseur n'est plus valable : le client doit relancer un inventaire complet.

```json
{
  "contractMajor": 2, "contractMinor": 0, "requestId": "req-0006", "ok": true, "errorCode": null, "error": null,
  "payload": {
    "cursor": 341, "resetRequired": false,
    "changes": [
      { "sequence": 341, "kind": "created", "path": "D:\\Films\\film.mkv", "oldPath": null, "observedAt": "2026-12-01T09:30:00+00:00", "source": "reconciliation" }
    ]
  }
}
```

### Exemples d'erreurs

Toutes les réponses d'erreur ont la même forme : `ok: false`, un `errorCode` stable, un `error` lisible et `payload: null`.

```json
{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0003", "ok": false, "errorCode": "session.unavailable", "error": "No active Windows user session can list directories.", "payload": null }
```

```json
{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0004", "ok": false, "errorCode": "access.administrator_required", "error": "Run this Orinasako Pulse command from an elevated Administrator session.", "payload": null }
```

```json
{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0001", "ok": false, "errorCode": "protocol.incompatible_major", "error": "Client protocol major 1 is not supported; service protocol is 2.", "payload": null }
```

```json
{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0001", "ok": false, "errorCode": "inventory.not_ready", "error": "The first storage inventory has not completed yet.", "payload": null }
```

```json
{ "contractMajor": 2, "contractMinor": 0, "requestId": "req-0007", "ok": false, "errorCode": "request.invalid_argument", "error": "A device id is required.", "payload": null }
```

## Compatibilité

- Cette spec décrit la version **2**. Le pipe `storage-health-agent.v1` et le chemin distant `/api/storage-agent/v1` de la version 1 ne sont plus servis.
- Tout changement incompatible passe par une nouvelle majeure, un nouveau nom de pipe et une nouvelle spec.

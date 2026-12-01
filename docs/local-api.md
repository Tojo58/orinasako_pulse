# Orinasako Pulse — API locale v2

Cette page décrit l'interface **locale** de Orinasako Pulse : un pipe nommé Windows, accessible uniquement depuis la machine où le service tourne. Elle est normative pour tout client local (CLI Pulse, applications comme Media). Le protocole **distant** (serveur HTTPS) est décrit séparément dans [protocol.md](protocol.md) et [openapi.yaml](openapi.yaml).

Le service n'ouvre aucun port TCP ou HTTP en écoute. Les clients locaux se connectent au pipe ; le service ne se connecte à un serveur distant que par des requêtes sortantes, configurées explicitement.

## Transport

- **Nom du pipe** : `\\.\pipe\orinasako-pulse.v2` (constante `PulseProtocol.PipeName`).
- **Accès** : ACL `D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;AU)`. SYSTEM et les administrateurs ont tous les droits ; tout utilisateur authentifié peut lire et écrire sur le pipe. Les clients distants sont refusés par le système.
- **Autorisation** : certaines opérations exigent un administrateur élevé (voir [Opérations](#opérations)). Le service vérifie l'appartenance au groupe Administrateurs et l'élévation du processus client ; sinon il répond `access.administrator_required`.
- **Une requête par connexion** : le client ouvre un pipe, envoie une requête, lit la réponse, puis ferme le pipe. Le service ferme le pipe après la réponse.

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

| Opération | Entrées | Charge `payload` | Admin requis |
|---|---|---|---|
| `status` | aucune | `OrinasakoPulseStatus` : version du service, état `ready`, dernier inventaire, dernière erreur | non |
| `inventory` | aucune | `PulseSnapshot` : disques, volumes, diagnostics | non |
| `diagnostics` | `deviceId` | `PulseDisk` du disque demandé ; `device.not_found` s'il n'est pas dans l'inventaire le plus récent | non |
| `resolvePath` | `path` | `ResolvedStoragePath` : `requestedPath`, `isNetwork`, `physicalDiskIds`, `volumeIds`, `diagnostic` | non |
| `subscribe` | `waitSeconds` (1–60, défaut 30) | `PulseChange` si un événement arrive, sinon `payload` nul après le délai | non |
| `refresh` | `force` | `PulseSnapshot` après un nouvel inventaire | oui |
| `systemReport` | aucune | `SystemReport` : inventaire de stockage et télémétrie système | oui |
| `logs` | `logLines` (défaut 50) | liste des dernières lignes du journal du service | oui |
| `connect` | `serverUrl`, `enrollmentCode`, `systemCategories`, `allowStorage` | `RemoteConnectionInfo` | oui |
| `connectionsList` | aucune | liste des connexions distantes | oui |
| `disconnect` | `connectionId` | `PulseControlResult` | oui |
| `sync` | aucune | résultat de synchronisation distante | oui |
| `fileWatchConfigure` | `fileWatch.consumer`, `fileWatch.roots` | `true` | oui |
| `fileWatchStatus` | `fileWatch.consumer` | liste de `FileWatchStatus` (racine, révision, complet, curseur, hors ligne) | oui |
| `fileInventoryPage` | `fileWatch.consumer`, `root`, `revision`, `offset` | `FileInventoryPage` : statut, entrées, `nextOffset` (nul en fin) | oui |
| `fileChanges` | `fileWatch.consumer`, `root`, `cursor` | `FileChangePage` : curseur, `resetRequired`, changements | oui |
| `fileWatchRefresh` | `fileWatch.consumer`, `root` | `true` | oui |
| `fileWatchPauseVolume` | `fileWatch.consumer`, `root` (lecteur entier, ex. `D:\`) | `true` après pause de 60 s | oui |
| `directories` | `path` (dossier absolu) | liste des sous-dossiers directs, chemins complets, triés, 300 au maximum ; listée avec les droits de l'utilisateur actif | oui |

Remarques :

- `inventory` répond `inventory.not_ready` tant que le premier inventaire n'est pas terminé.
- `subscribe` répond `ok: true` avec `payload` nul quand le délai expire sans événement ; ce n'est pas une erreur.
- Une opération administrateur demandée sans droits répond `access.administrator_required` et ne s'exécute pas.

## Codes d'erreur

| Code | Sens |
|---|---|
| `request.invalid_json` | Le JSON de la requête est invalide. |
| `request.invalid` | Enveloppe incomplète (`requestId` absent ou trop long). |
| `request.invalid_argument` | Un argument n'est pas valide pour l'opération. Le message décrit le problème. |
| `request.unsupported_operation` | Opération inconnue. |
| `protocol.incompatible_major` | `contractMajor` différent de `2`. |
| `access.administrator_required` | Opération réservée aux administrateurs élevés. |
| `inventory.not_ready` | Premier inventaire pas encore terminé. |
| `device.not_found` | Disque demandé inconnu. |
| `session.unavailable` | Aucune session utilisateur active ne peut exécuter la lecture demandée (`directories`). Le client doit afficher l'indisponibilité, jamais une liste vide. |
| `service.operation_failed` | Erreur interne du service. Le détail est dans le journal, jamais dans la réponse. |

Les messages d'erreur ne contiennent jamais de jetons, de codes d'enrôlement, de numéros de série bruts ni de chemins Windows.

## Règles pour les clients

- Envoyer `contractMajor: 2` et un `requestId` unique par requête.
- Ouvrir un pipe par requête, lire une seule réponse, puis fermer.
- Traiter une fin de flux sans réponse comme une indisponibilité, avec nouvel essai borné.
- Vérifier que `requestId` et `contractMajor` de la réponse correspondent.
- Ne pas dépendre de l'ordre numérique des énumérations : utiliser les noms.
- Respecter le délai : le client doit annuler sa propre attente, le service ne l'impose pas.

## Compatibilité

- Cette spec décrit la version **2**. Le pipe `storage-health-agent.v1` et le chemin distant `/api/storage-agent/v1` de la version 1 ne sont plus servis.
- Tout changement incompatible passe par une nouvelle majeure, un nouveau nom de pipe et une nouvelle spec.

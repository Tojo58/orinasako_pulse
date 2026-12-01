# Interface en ligne de commande `pulse`

`pulse.exe` est l'interface d'administration locale d'Orinasako Pulse. Elle est installée avec le service, dans `C:\Program Files\Orinasako Pulse\`. Elle ne fonctionne que sous Windows et parle uniquement au service installé, par le pipe local décrit dans [local-api.md](local-api.md). Elle n'ouvre aucun port réseau.

- Les résultats s'affichent sur la sortie standard, les erreurs sur la sortie d'erreur.
- Le code de sortie vaut `0` en cas de succès, `1` en cas d'erreur, `2` si le système n'est pas Windows.

## Accès à la commande `pulse`

L'installeur ajoute le dossier `C:\Program Files\Orinasako Pulse` au `PATH` machine, pour que `pulse` soit reconnu dans tout nouveau terminal. La désinstallation retire seulement ce dossier. Un terminal déjà ouvert avant l'installation doit être relancé.

Tant que le `PATH` n'est pas à jour, appeler la CLI avec son chemin complet :

```powershell
& "C:\Program Files\Orinasako Pulse\pulse.exe" status
```

## Commandes

| Commande | Rôle | Droits | Opération locale |
|---|---|---|---|
| `pulse help` (ou `--help`, `-h`, ou sans argument) | Affiche l'aide | aucun | — |
| `pulse status` | État du service | aucun | `status` |
| `pulse logs [n]` | Derniers journaux du service (50 par défaut) | administrateur | `logs` |
| `pulse connect --server <url> [--collectors ...]` | Jumelle le service à un serveur distant | administrateur | `connect` |
| `pulse connections list` | Liste les connexions aux serveurs distants | administrateur | `connectionsList` |
| `pulse disconnect <connection-id>` | Révoque et retire une connexion | administrateur | `disconnect` |
| `pulse sync` | Envoie les données en attente aux serveurs | administrateur | `sync` |
| `pulse system [--json]` | Rapport système complet, en JSON | administrateur | `systemReport` |
| `pulse watch configure <consumer> <root> [<root> ...]` | Enregistre des dossiers surveillés | administrateur | `fileWatchConfigure` |
| `pulse watch list <consumer>` | État des surveillances, en JSON | administrateur | `fileWatchStatus` |
| `pulse watch clear <consumer>` | Retire toutes les surveillances du consommateur | administrateur | `fileWatchConfigure` (racines vides) |

Un `<consumer>` est l'identifiant de l'application qui s'abonne : 1 à 64 caractères parmi `a-z`, `A-Z`, `0-9`, `_`, `.` et `-`. Par exemple, Médiathèque utilise `orinasako.media.catalogues` et `orinasako.media.transfers`.

Un `<root>` est un dossier absolu. Un consommateur peut enregistrer au plus 32 racines.

## Détail des commandes

### `pulse help`

Affiche la liste des commandes ci-dessus, sans contacter le service.

### `pulse status`

Affiche l'état du service. Exemple de sortie réelle :

```text
Service: ready; version 2.2.0; local inventory 2026-12-01 10:15:23Z.
```

- `ready` indique que le premier inventaire est terminé. Sinon la sortie affiche `starting`.
- Si le dernier collecteur local a échoué, une ligne supplémentaire apparaît : `Last local collector error: <message>`.

### `pulse logs [n]`

Affiche les `n` dernières lignes du journal du service (50 par défaut). La commande exige les droits administrateur : elle déclenche donc une demande UAC.

### `pulse connect --server <url> [--collectors ...]`

Jumelle le service à un serveur distant avec un code d'inscription à usage unique.

- `<url>` est la racine HTTPS du protocole. Elle ne doit contenir ni identifiants, ni requête, ni fragment. Voir [protocol.md](protocol.md).
- Le code est demandé en invite masquée. Il n'est jamais passé en argument, ni écrit dans un journal.
- Sans `--collectors`, seul le stockage est transmis.
- `--collectors` accepte une liste séparée par des virgules, sans espaces. Le mot `storage` ajoute le stockage. Les autres valeurs sont des catégories de collecte : `cpu`, `memory`, `gpu`, `motherboard`, `network`, `power`, `thermal`, `operatingsystem`, `processes`, `peripherals`, `security`. Les noms ne tiennent pas compte de la casse.

Sortie en cas de succès :

```text
Connected to https://inventory.example/api/orinasako-pulse/v2. Connection id: <identifiant>
```

Exemple : `pulse connect --server https://inventory.example/api/orinasako-pulse/v2 --collectors cpu,memory,gpu`.

### `pulse connections list`

Liste les connexions. Une ligne par connexion, séparée par des tabulations :

```text
<connection-id>	<état>	<url>	last sync: <date au format `u`, ou never>	<dernière erreur ou vide>	collectors: <catégories>
```

Sans connexion, la sortie est : `No remote server connections are configured.`

### `pulse disconnect <connection-id>`

Désactive immédiatement l'envoi de données pour la connexion et révoque ses jetons. Si le serveur est injoignable, la révocation est réessayée automatiquement. Sortie : `The local connection was disabled. Remote revocation is retried automatically if the server is offline.`

### `pulse sync`

Envoie immédiatement les instantanés et événements en attente, et traite les diagnostics en lecture seule demandés par les serveurs. Sortie :

```text
Synchronized: <n> snapshot(s), <m> event(s), <k> read-only command(s).
```

### `pulse system [--json]`

Affiche le rapport système complet au format JSON, sur une seule ligne. `pulse system` et `pulse system --json` donnent le même résultat.

### `pulse watch configure <consumer> <root> [<root> ...]`

Enregistre les dossiers à surveiller pour ce consommateur. La liste remplace les racines déjà enregistrées. Sortie : `Filesystem subscriptions configured.`

Exemple : `pulse watch configure orinasako.media.catalogues "D:\Films" "E:\Archives"`.

### `pulse watch list <consumer>`

Affiche l'état des surveillances du consommateur, en JSON sur une seule ligne. Le format est celui de `fileWatchStatus` décrit dans [local-api.md](local-api.md#exemples).

### `pulse watch clear <consumer>`

Retire toutes les racines du consommateur. Sortie : `Filesystem subscriptions removed.`

Cette commande est utilisée par la désinstallation de Médiathèque pour retirer ses propres abonnements, sans toucher au moteur partagé.

## Élévation administrateur

Lorsqu'une commande exige les droits administrateur et que le terminal n'est pas élevé, `pulse` se relance lui-même avec Windows (UAC, verbe `runas`), avec les mêmes arguments. Le terminal d'origine attend la fin du processus élevé.

- **Le résultat s'affiche dans la nouvelle fenêtre**, pas dans le terminal d'origine : la sortie n'est pas redirigée.
- Si l'utilisateur refuse la demande UAC, la commande affiche `L’autorisation Windows a été annulée ; aucune opération privilégiée n’a été effectuée.` et renvoie `1`.
- Le code de sortie d'une commande élevée est celui du processus élevé.

`pulse help` et `pulse status` n'exigent aucun droit.

Le service accepte aussi l'utilisateur actif de la session Windows sans élévation : l'élévation ne concerne que la CLI.

## Erreurs

Les erreurs ont deux formes, toutes deux sur la sortie d'erreur :

- Une erreur renvoyée par le service : `Orinasako Pulse request failed (<code>): <message>`. Les codes sont ceux de [local-api.md](local-api.md#codes-derreur).
- Une erreur de la CLI elle-même : `Orinasako Pulse command failed: <message>`. Exemples :
  - `Usage: pulse connect --server <https-url> [--collectors cpu,memory,...]` : arguments incorrects.
  - `Unknown system collector category.` : catégorie de collecte inconnue.
  - `Unsupported command. Run 'pulse help' for usage.` : commande inconnue.

Si le service ne répond pas dans le délai imparti, la CLI affiche `Orinasako Pulse request failed (service.unavailable): Orinasako Pulse service is not available within the connection timeout.`

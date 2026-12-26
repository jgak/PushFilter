# PushFilter

Filtre les notifications que Pushbullet affiche sous Windows 10 et 11.

## Utilisation

1. Télécharger `PushFilter.exe` depuis la [dernière version](https://github.com/jgak/PushFilter/releases/latest), le ranger
   dans un dossier définitif et le lancer (Pushbullet doit être ouvert). L'icône verte apparaît près de l'horloge.
   Le fichier n'est pas signé : Windows peut afficher un avertissement au premier lancement.
2. Créer une règle dans l'onglet Règles, ou depuis une notification reçue dans l'onglet Historique.
3. Dans Options, cocher le lancement au démarrage de Windows.

Fermer la fenêtre laisse le filtrage actif. Clic droit sur l'icône : pause ou quitter.

Les règles sont lues de haut en bas et la première qui correspond décide. Pour ne laisser passer que certaines
notifications, choisir « bloquer » quand aucune règle ne correspond, puis ajouter des règles « Afficher ».

## Limites

- Le son de Pushbullet ne peut pas être filtré : le désactiver dans Pushbullet et utiliser celui de PushFilter (Options).
- Navigateurs : seule l'extension Pushbullet de Firefox est prise en charge (Options). Une notification bloquée y est
  visible environ une demi-seconde. Firefox n'indique ni la chaîne ni l'extension d'origine : une règle doit porter
  sur le titre ou le texte. Chrome a désactivé l'extension (Manifest V2) ; Opera n'est pas pris en charge.
- Tant que l'application Pushbullet pour Windows est lancée, l'extension lui laisse presque toutes les notifications.
- Les bulles de discussion de Pushbullet ne sont pas filtrées, seulement les notifications.
- Si Pushbullet n'affiche que les titres (réglage de Pushbullet), le texte n'est pas disponible pour les règles.
- Conçu pour la version 338 de Pushbullet. Si une autre version change ses fenêtres, les notifications s'affichent normalement.

## Données

Réglages dans `%APPDATA%\PushFilter`. L'application n'utilise ni le réseau ni le compte Pushbullet.

## Développement

- `build.ps1` compile avec le compilateur de Windows (.NET Framework 4.8) et lance les tests des règles s'ils sont présents.
- Les tests restent hors du dépôt git. `tests\run-popups.ps1 [-Mode 0|1|2] [-AllowFlash]` affiche de vraies fenêtres de Pushbullet et vérifie le filtrage.

# PushFilter

Application Windows (C# 5, WPF, .NET Framework 4.8) qui filtre les notifications de Pushbullet. Répondre en français.
Projet indépendant de Shivim : ses workflows (site, appli, traductions, déploiement) ne s'appliquent pas ici.

## Après chaque modification
1. `build.ps1` doit finir par « OK » (compilation et tests des règles).
2. Si `src/Watcher.cs` ou la lecture des fenêtres change : `tests\run-popups.ps1` dans les modes 0, 1 et 2
   (en parallèle, avec un `-Name` différent), sans exception ni notification bloquée visible.
   Puis avec `PF_BUSY=800` (Pushbullet occupé pendant l'affichage) et `tests\PixelMonitor.exe <Name> 38` en parallèle :
   seuls les pixels font foi, l'état de la fenêtre ne suffit pas. Capture impossible si le Bureau à distance est réduit.
3. Si l'interface change : la regarder réellement.
4. Mettre à jour `LISEZMOI.md` si l'usage ou les limites changent.
5. Remplacer `dist\PushFilter.exe` et relancer l'application avec `--tray`, sans toucher aux règles de
   l'utilisateur (`%APPDATA%\PushFilter\settings.json`).
6. Commit et push.

## Commit et push automatiques
Une fois les contrôles passés, faire soi-même le commit puis le push sur `main`, sans qu'on le demande.
Ici un push publie seulement le code : **il ne déploie rien**, contrairement à Shivim.

- Le dépôt est **public** : aucune donnée personnelle (nom, chemins, notifications, réglages). L'auteur et le
  committer utilisent l'adresse « noreply » de GitHub ; vérifier avec `git log --format='%ae %ce'` avant le push.
- Dépôt au format SHA-256. Un push refusé n'est jamais forcé.
- Ajouter les fichiers un par un. `tests/` et `dist/` restent hors du dépôt.
- Message en anglais : un titre, un paragraphe par thème, puis « Why : … ». Une espace avant chaque « : » et « ; »,
  aucun point de ponctuation, pas de `!`, `$` ni d'accent grave, aucune ligne « Co-Authored-By ».

## Releases (seulement si on le demande)
Aligner `AssemblyVersion` (`src/Ui.cs`) sur la version, puis pousser un tag annoté `vX.Y.Z` : GitHub Actions
(`.github/workflows/release.yml`) compile et publie `PushFilter.exe`. Le corps du message du tag, en français, sert de notes.
Vérifier ensuite que la release est en ligne et que le fichier téléchargé se lance.

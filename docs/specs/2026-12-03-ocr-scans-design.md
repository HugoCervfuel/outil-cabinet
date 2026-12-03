# Lecture des scans (OCR) — conception courte

*3 décembre 2026. Suite de la revue « un avocat ouvre ses dossiers » : les pages scannées (constat,
acte signé, courrier reçu par la poste) sont aujourd'hui invisibles pour la recherche, la chronologie,
la synthèse et le contrôle des citations. Conception validée par l'utilisateur (« Allez-y »).*

## But

Une page scannée devient du texte que l'outil exploite comme les autres pages, sans que rien ne quitte
le poste, et l'avocat sait toujours quel texte a été lu automatiquement.

- **Non-but** : l'écriture manuscrite, la correction de l'orientation d'une feuille scannée de travers,
  les photos HEIC (iPhone) ; la création d'un PDF « cherchable » à côté de l'original.
- **Anti-but** : du texte inventé. Un moteur qui « complète » une phrase illisible est pire que rien
  pour une pièce : on n'utilise donc pas l'IA générative (Ollama) pour lire les scans.

## Approches envisagées

1. **Moteur intégré au système** — *retenue.* Vision sur Mac (macOS 12+), Windows.Media.Ocr sur
   Windows 10/11 ; rendu des pages PDF par le système (CoreGraphics, Windows.Data.Pdf). Rien à
   télécharger, aucune dépendance nouvelle, pas d'invention. Deux branchements, testables seulement sur
   les machines Mac et Windows de l'intégration continue ; sous Windows, la reconnaissance du français
   doit être installée (elle l'est sur un Windows en français).
2. **Tesseract embarqué** : même moteur partout, mais +30 à 40 Mo, paquet Mac compliqué, lecture moins
   bonne que celle du Mac.
3. **Modèle Ollama capable de lire les images** : déjà installé, mais lent (≈ 1 min/page sur PC sans
   carte graphique) et peut inventer du texte plausible.

## Conception

- **À l'ajout d'une pièce**, chaque page « à lire » est rendue en image (≈ 300 points par pouce) et
  lue ; progression « Lecture du scan « X » : page 3 sur 12… ». Une page est à lire si elle n'a pas de
  texte, ou si une image en couvre l'essentiel et qu'elle n'a qu'un peu de texte (mention ajoutée par
  une application de numérisation). Le texte lu remplace le texte existant seulement s'il est
  nettement plus long.
- **Photos de documents** : .jpg, .jpeg, .png, .tif, .tiff acceptés (TIFF à plusieurs pages : une
  page par image). L'orientation des photos (EXIF) et la rotation des pages PDF sont respectées.
- **Texte lu marqué** : chaque page garde l'indication « lue automatiquement ». La liste des pièces
  l'affiche (« Pages 4 à 7 lues automatiquement (scan) : relire l'original avant de citer ») ; une
  réponse qui cite ces pages le rappelle ; une date de la chronologie lue sur un scan est « à vérifier ».
- **Pages illisibles malgré tout** : signalées comme aujourd'hui.
- **Pièces déjà présentes** : bouton « Lire le scan » quand le fichier d'origine est connu et
  présent ; la lecture remplace les pages et l'IA relit la pièce.
- **Lecture indisponible** (Linux, Windows sans reconnaissance installée) : les pièces sont ajoutées
  comme aujourd'hui et la raison est affichée une fois sous la liste des pièces.

## Laissé au constructeur

Découpage en assemblages (le code Windows exige une cible `net10.0-windows10.0.19041.0`), seuils
exacts, libellés, fichiers d'essai (images de texte générées, sans données réelles).

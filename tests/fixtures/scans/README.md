# Fichiers d'essai de la lecture des scans

Texte inventé (aucune donnée réelle), fabriqué par `make_scans.py` (Pillow, reportlab, police DejaVu Sans) :

- `constat.png` : une page de constat, image seule.
- `scan.pdf` : page 1 droite ; page 2 enregistrée couchée avec `/Rotate 90`, qui s'affiche droite.
- `photo.jpg` : la même page, pixels couchés, EXIF Orientation = 6 (photo prise téléphone tourné).
- `pages.tif` : télécopie de deux pages, noir et blanc (CCITT groupe 4).

Utilisés par les tests de lecture sur Mac (`Cabinet.Platform.Tests`) et sur Windows (`Cabinet.Platform.Windows.Tests`).

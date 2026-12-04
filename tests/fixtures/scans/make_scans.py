# Fabrique les fichiers d'essai de la lecture des scans (texte inventé, aucune donnée réelle).
# Usage : python3 tests/fixtures/scans/make_scans.py tests/fixtures/scans
# Nécessite Pillow et reportlab, et la police DejaVu Sans.
import io
import os
import sys

from PIL import Image, ImageDraw, ImageFont
from reportlab.lib.pagesizes import A4
from reportlab.lib.utils import ImageReader
from reportlab.pdfgen import canvas

OUT = sys.argv[1]
DPI = 200
FONT = "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
CONSTAT = [
    "PROCÈS-VERBAL DE CONSTAT",
    "",
    "L'an deux mille vingt-trois, le 12 juin 2023,",
    "Maître Hélène Roussel, commissaire de justice,",
    "s'est rendue au domicile de Monsieur Paul Leroy",
    "et constate des infiltrations au plafond",
    "de la salle de bains, au-dessus de la baignoire.",
]


def page(lines, size=(1654, 2339)):
    """Une page A4 à 200 points par pouce, texte noir sur fond presque blanc, comme un scan propre."""
    img = Image.new("L", size, 250)
    draw = ImageDraw.Draw(img)
    font = ImageFont.truetype(FONT, 38)
    y = 220
    for line in lines:
        draw.text((180, y), line, fill=15, font=font)
        y += 70
    return img


def pdf(path, pages):
    """Un PDF dont chaque page n'est qu'une image (aucun texte) ; rotation facultative de la page."""
    c = canvas.Canvas(path, pagesize=A4)
    for img, rotation in pages:
        # Avec une rotation de 90°, reportlab prend la taille donnée pour la taille affichée et écrit une MediaBox
        # couchée : on dessine donc l'image couchée sur toute la MediaBox, et la page s'affiche droite.
        c.setPageSize(A4)
        c.setPageRotation(rotation)
        w, h = (A4[1], A4[0]) if rotation in (90, 270) else A4
        buf = io.BytesIO()
        img.save(buf, format="PNG")
        buf.seek(0)
        c.drawImage(ImageReader(buf), 0, 0, width=w, height=h)
        c.showPage()
    c.save()


os.makedirs(OUT, exist_ok=True)
constat = page(CONSTAT)
constat.save(os.path.join(OUT, "constat.png"), optimize=True)

# Page 1 droite ; page 2 enregistrée couchée (image tournée d'un quart de tour à gauche) avec /Rotate 90 :
# un lecteur de PDF l'affiche droite.
pdf(os.path.join(OUT, "scan.pdf"), [(constat, 0), (constat.rotate(90, expand=True), 90)])

# Photo prise téléphone tourné : les pixels sont couchés, l'EXIF (Orientation = 6) dit de les redresser.
photo = constat.rotate(90, expand=True).convert("RGB")
exif = Image.Exif()
exif[0x0112] = 6
photo.save(os.path.join(OUT, "photo.jpg"), quality=80, exif=exif)

# Télécopie de deux pages, en noir et blanc compressé (CCITT groupe 4).
first = page(["TÉLÉCOPIE", "", "Première page de la télécopie", "adressée au cabinet le 3 mars 2023."]).point(lambda v: 255 if v > 128 else 0, "1")
second = page(["Seconde page de la télécopie", "", "Le chantier a été abandonné le 28 février."]).point(lambda v: 255 if v > 128 else 0, "1")
first.save(os.path.join(OUT, "pages.tif"), save_all=True, append_images=[second], compression="group4", dpi=(DPI, DPI))

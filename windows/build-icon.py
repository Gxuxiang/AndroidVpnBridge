from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent
SIZE = 512
scale = SIZE / 256

def box(values):
    return tuple(round(value * scale) for value in values)

def line(draw, points, fill, width):
    draw.line([box(point) for point in points], fill=fill, width=round(width * scale), joint="curve")

mask = Image.new("L", (SIZE, SIZE))
ImageDraw.Draw(mask).rounded_rectangle(box((12, 12, 244, 244)), radius=round(54 * scale), fill=255)
background = Image.new("RGBA", (SIZE, SIZE))
paint = ImageDraw.Draw(background)
for y in range(SIZE):
    progress = y / (SIZE - 1)
    paint.line((0, y, SIZE, y), fill=(round(20 + 7 * progress), round(51 + 36 * progress),
                                   round(118 + 52 * progress), 255))
background.putalpha(mask)
paint = ImageDraw.Draw(background)
paint.rounded_rectangle(box((17, 17, 239, 239)), radius=round(49 * scale), outline=(65, 116, 191, 255),
                        width=round(2 * scale))

white = (246, 251, 255, 255)
teal = (91, 236, 212, 255)
line(paint, [(62, 122), (83, 112), (104, 96), (128, 89), (152, 96), (173, 112), (194, 122)], white, 13)
line(paint, [(72, 150), (184, 150)], white, 14)
line(paint, [(103, 112), (103, 178)], white, 12)
line(paint, [(153, 112), (153, 178)], white, 12)
for x in (54, 202):
    paint.ellipse(box((x - 10, 140, x + 10, 160)), fill=teal)

image = background.resize((256, 256), Image.Resampling.LANCZOS)
image.save(ROOT / "Bridge.ico", sizes=[(side, side) for side in (16, 20, 24, 32, 40, 48, 64, 128, 256)])

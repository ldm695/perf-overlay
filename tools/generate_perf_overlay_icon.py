from io import BytesIO
from pathlib import Path
import struct

from PIL import Image, ImageDraw

root = Path(__file__).resolve().parent.parent
artifacts = root / 'artifacts'
base = Image.new('RGBA', (16, 16), (0, 0, 0, 0))
draw = ImageDraw.Draw(base)
blue = (67, 139, 255, 255)
navy = (22, 30, 48, 255)
panel = (30, 43, 66, 255)
teal = (63, 220, 190, 255)
slate = (89, 109, 143, 255)

# One-pixel corner chamfers and a consistent two-pixel blue rim.
draw.rectangle((1, 0, 14, 0), fill=blue)
draw.rectangle((0, 1, 15, 14), fill=blue)
draw.rectangle((1, 15, 14, 15), fill=blue)
draw.rectangle((2, 2, 13, 13), fill=navy)
# Compact screen and simplified bold performance trace.
draw.rectangle((3, 3, 12, 11), fill=panel)
draw.rectangle((4, 8, 5, 9), fill=teal)
draw.rectangle((6, 6, 7, 9), fill=teal)
draw.rectangle((8, 7, 9, 9), fill=teal)
draw.rectangle((10, 5, 11, 9), fill=teal)
draw.rectangle((5, 10, 10, 11), fill=slate)

sizes = (16, 24, 32, 48, 64, 128, 256)
entries = []
for size in sizes:
    scaled = base.resize((size, size), Image.Resampling.NEAREST)
    encoded = BytesIO()
    scaled.save(encoded, format='PNG')
    entries.append((size, encoded.getvalue()))

directory = bytearray()
payload = bytearray()
offset = 6 + 16 * len(entries)
for size, data in entries:
    dimension = 0 if size == 256 else size
    directory.extend(struct.pack('<BBBBHHII', dimension, dimension, 0, 0, 1, 32, len(data), offset))
    payload.extend(data)
    offset += len(data)

(artifacts / 'PerfOverlay-icon-square.ico').write_bytes(
    struct.pack('<HHH', 0, 1, len(entries)) + directory + payload
)
base.resize((256, 256), Image.Resampling.NEAREST).save(
    artifacts / 'PerfOverlay-icon-square.png'
)

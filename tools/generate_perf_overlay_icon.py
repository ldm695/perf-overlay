from pathlib import Path
import struct
import zlib

ROOT = Path(__file__).resolve().parent.parent
ARTIFACTS = ROOT / 'artifacts'

# 16x16 retro pixel monitor matching PerfOverlay's Settings UI palette
# (#E8E4D8 / #C9C5B9 / #172124) with glowing telemetry waveform & metric bars.
PALETTE: dict[str, tuple[int, int, int, int]] = {
    '.': (0, 0, 0, 0),
    'K': (23, 33, 36, 255),     # #172124 dark pixel outline
    'W': (232, 228, 216, 255),  # #E8E4D8 top/left bezel highlight
    'R': (201, 197, 185, 255),  # #C9C5B9 casing midtone
    'S': (143, 139, 128, 255),  # #8F8B80 casing shadow
    'P': (22, 33, 42, 255),     # dark monitor screen
    'G': (38, 56, 70, 255),     # screen baseline
    'H': (206, 255, 238, 255),  # waveform peak glow
    'T': (64, 240, 192, 255),   # mint telemetry line / bar
    'F': (28, 108, 98, 255),    # waveform area fill
    'C': (132, 196, 222, 255),  # ice-blue telemetry bar
    'A': (255, 188, 72, 255),   # amber telemetry bar
    'U': (52, 72, 86, 255),     # dim bar track
    'E': (74, 240, 156, 255),   # power LED
}

ICON_GRID = [
    '.KKKKKKKKKKKKKK.',
    'KWWWWWWWWWWWWWWK',
    'KWPPPPPPPPPPPPRK',
    'KWPPPPHPPPAAAPRK',
    'KWPPTPTPPPPPPPRK',
    'KWPTFTFTPPCCUPRK',
    'KWPFFFFFPPPPPPRK',
    'KWPFFFFFPPTTTPRK',
    'KWPGGGGGGGGGGPRK',
    'KWPPPPPPPPPPPPRK',
    'KRRRRRRRRRRERSRK',
    '.KKKKKKKKKKKKKK.',
    '.....KSSRRK.....',
    '...KWWWWWWWWK...',
    '...KSSSSSSSSK...',
    '....KKKKKKKK....',
]


def encode_png(width: int, height: int, rgba_rows: list[bytes]) -> bytes:
    raw = b''.join(b'\x00' + row for row in rgba_rows)

    def chunk(tag: bytes, data: bytes) -> bytes:
        return (
            struct.pack('>I', len(data))
            + tag
            + data
            + struct.pack('>I', zlib.crc32(tag + data) & 0xFFFFFFFF)
        )

    ihdr = struct.pack('>IIBBBBB', width, height, 8, 6, 0, 0, 0)
    return (
        b'\x89PNG\r\n\x1a\n'
        + chunk(b'IHDR', ihdr)
        + chunk(b'IDAT', zlib.compress(raw, 9))
        + chunk(b'IEND', b'')
    )


def scale_nearest(base_pixels: list[list[tuple[int, int, int, int]]], size: int) -> bytes:
    src_h = len(base_pixels)
    src_w = len(base_pixels[0])
    rgba_rows: list[bytes] = []
    for y in range(size):
        sy = (y * src_h) // size
        src_row = base_pixels[sy]
        rgba_rows.append(
            b''.join(
                struct.pack('BBBB', *src_row[(x * src_w) // size])
                for x in range(size)
            )
        )
    return encode_png(size, size, rgba_rows)


def main() -> None:
    assert len(ICON_GRID) == 16 and all(len(row) == 16 for row in ICON_GRID)
    base_pixels = [[PALETTE[ch] for ch in row] for row in ICON_GRID]

    sizes = (16, 24, 32, 48, 64, 128, 256)
    entries = [(size, scale_nearest(base_pixels, size)) for size in sizes]

    directory = bytearray()
    payload = bytearray()
    offset = 6 + 16 * len(entries)
    for size, data in entries:
        dimension = 0 if size == 256 else size
        directory.extend(struct.pack('<BBBBHHII', dimension, dimension, 0, 0, 1, 32, len(data), offset))
        payload.extend(data)
        offset += len(data)

    (ARTIFACTS / 'PerfOverlay-icon-square.ico').write_bytes(
        struct.pack('<HHH', 0, 1, len(entries)) + directory + payload
    )
    (ARTIFACTS / 'PerfOverlay-icon-square.png').write_bytes(
        scale_nearest(base_pixels, 256)
    )


if __name__ == '__main__':
    main()

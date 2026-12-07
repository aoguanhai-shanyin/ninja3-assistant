"""Pack a timestamped screenshot sequence around a key frame into a contact sheet."""

import argparse
from pathlib import Path

from PIL import Image, ImageDraw, ImageOps


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    parser.add_argument('--glob', default='*.png')
    parser.add_argument('--focus', required=True, help='Key screenshot filename, e.g. the first death frame')
    parser.add_argument('--before', type=float, default=5, help='Seconds before the key frame')
    parser.add_argument('--after', type=float, default=2, help='Seconds after the key frame')
    parser.add_argument('--step', type=float, default=.6, help='Minimum spacing outside the last second before focus')
    parser.add_argument('--output', required=True, type=Path)
    args = parser.parse_args()

    focus = args.directory / args.focus
    origin = focus.stat().st_mtime_ns
    sources = sorted(((p.stat().st_mtime_ns - origin) / 1e9, p)
                     for p in args.directory.glob(args.glob) if p.resolve() != args.output.resolve())
    frames = []
    for at, source in sources:
        spacing = min(.15, args.step) if -1 <= at <= .5 else args.step
        if -args.before <= at <= args.after and (
                not frames or source == focus or at - frames[-1][0] >= spacing):
            frames.append((at, source))
    if not frames:
        parser.error('no input frames in the selected time window')

    columns = min(4, len(frames))
    width, height = 400, 251
    sheet = Image.new('RGB', (columns * width, ((len(frames) + columns - 1) // columns) * height), '#131821')
    draw = ImageDraw.Draw(sheet)
    for index, (at, source) in enumerate(frames):
        x, y = index % columns * width, index // columns * height
        with Image.open(source) as original:
            frame = ImageOps.contain(original.convert('RGB'), (width - 4, height - 27))
        sheet.paste(frame, (x + 2, y + 2))
        draw.text((x + 8, y + height - 20), f'{at:+.2f}s  {source.name}', fill='#ffcb6b' if source == focus else 'white')
    sheet.save(args.output)


if __name__ == '__main__':
    main()

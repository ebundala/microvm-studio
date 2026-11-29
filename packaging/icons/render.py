#!/usr/bin/env python3
"""Regenerates the PNG/ICO icons from microvm-studio.svg.

The rendered files are committed so packaging needs no SVG renderer:
run this only after editing the SVG.   pip install cairosvg pillow
"""
import io
from pathlib import Path

import cairosvg
from PIL import Image

HERE = Path(__file__).resolve().parent
SVG = HERE / "microvm-studio.svg"
APP_ASSETS = HERE.parents[1] / "src" / "MicroVMStudio.App" / "Assets"


def render(size: int) -> Image.Image:
    png = cairosvg.svg2png(url=str(SVG), output_width=size, output_height=size)
    return Image.open(io.BytesIO(png)).convert("RGBA")


for size in (16, 24, 32, 48, 64, 128, 256, 512):
    render(size).save(HERE / f"microvm-studio-{size}.png")

render(256).save(APP_ASSETS / "microvm-studio.png")
render(256).save(APP_ASSETS / "microvm-studio.ico", sizes=[(16, 16), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
print("icons written")

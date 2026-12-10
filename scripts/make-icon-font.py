#!/usr/bin/env python3
"""Builds src/Zapline.App/Assets/Fonts/ZaplineIcons.ttf, the icon font Zapline uses where Segoe Fluent Icons doesn't exist (macOS).

Every icon in the app is a Segoe Fluent Icons code point (Theme/Icons.axaml and a few literals in the view models and views).
This font puts a glyph from Microsoft's Fluent UI System Icons (MIT, https://github.com/microsoft/fluentui-system-icons) at
each of those code points, so the same strings draw the same icons; only the font family differs per platform
(IconFont in Theme/Midnight.axaml). The sources are pinned by commit and SHA-256.

Adding an icon: add its Segoe code point and a Fluent name to ICONS, run this script, and commit the font.

    python3 -m venv .venv && .venv/bin/pip install fonttools
    .venv/bin/python scripts/make-icon-font.py
"""

import hashlib
import json
import os
import sys
import tempfile
import urllib.request

from fontTools.fontBuilder import FontBuilder
from fontTools.pens.boundsPen import BoundsPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTFont

COMMIT = "01621fd8adfdf16355d997c5bb144d00a9fc6ce8"
SOURCES = {
    "regular": ("FluentSystemIcons-Regular", "dcbc53cef37733e7b872c9909aec4d09dab7583879ccebc6c8574236280f1efb"),
    "filled": ("FluentSystemIcons-Filled", "4bca8bf545d00b7a12c226748d78fd483a77fa314c45dbaed1fedd56cb275eaf"),
}

# Segoe Fluent Icons code point -> (style, Fluent UI System Icons name); the 24 px design of each is used.
ICONS = {
    0xE70D: ("regular", "chevron_down"),            # ChevronDown (IconChevronDown, next channel)
    0xE70E: ("regular", "chevron_up"),              # ChevronUp (previous channel)
    0xE710: ("regular", "add"),                     # Add
    0xE711: ("regular", "dismiss"),                 # Cancel (IconClose)
    0xE713: ("regular", "settings"),                # Settings
    0xE714: ("regular", "filmstrip"),               # Video (film mode)
    0xE71A: ("regular", "stop"),                    # Stop
    0xE721: ("regular", "search"),                  # Search
    0xE728: ("regular", "star_line_horizontal_3"),  # FavoriteList
    0xE72B: ("regular", "arrow_left"),              # Back
    0xE72C: ("regular", "arrow_clockwise"),         # Refresh
    0xE734: ("regular", "star"),                    # FavoriteStar
    0xE735: ("filled", "star"),                     # FavoriteStarFill
    0xE73E: ("regular", "checkmark"),               # CheckMark
    0xE73F: ("regular", "full_screen_minimize"),    # BackToWindow
    0xE740: ("regular", "full_screen_maximize"),    # FullScreen
    0xE74F: ("regular", "speaker_mute"),            # Mute
    0xE768: ("regular", "play"),                    # Play
    0xE769: ("regular", "pause"),                   # Pause
    0xE774: ("regular", "globe"),                   # Globe
    0xE777: ("regular", "arrow_repeat_all"),        # RepeatAll (replay, restart)
    0xE77B: ("regular", "person"),                  # Contact (profiles)
    0xE783: ("regular", "error_circle"),            # Error
    0xE787: ("regular", "calendar_ltr"),            # Calendar (guide)
    0xE799: ("regular", "scale_fit"),               # AspectRatio
    0xE7F4: ("regular", "tv"),                      # TVMonitor (live)
    0xE81C: ("regular", "history"),                 # History (recent)
    0xE893: ("regular", "next"),                    # Next (next episode)
    0xE8B2: ("regular", "movies_and_tv"),           # Movies
    0xE8B7: ("regular", "folder"),                  # Folder
    0xE8C8: ("regular", "copy"),                    # Copy
    0xE8E5: ("regular", "document"),                # OpenFile
    0xE8F1: ("regular", "library"),                 # Library (series)
    0xE8FD: ("regular", "text_bullet_list_ltr"),    # BulletedList (all channels)
    0xE930: ("filled", "checkmark_circle"),         # CompletedSolid (watched)
    0xE946: ("regular", "info"),                    # Info
    0xE993: ("regular", "speaker_0"),               # Volume1 (quiet)
    0xE994: ("regular", "speaker_1"),               # Volume2
    0xE995: ("regular", "speaker_2"),               # Volume3 (loud)
    0xEB5E: ("regular", "wifi_warning"),            # NetworkOffline
    0xED1A: ("regular", "eye_off"),                 # Hide
    0xED1E: ("regular", "closed_caption"),          # Subtitles
    0xED3C: ("regular", "skip_back_10"),            # Rewind (10 s back)
    0xED3D: ("regular", "skip_forward_10"),         # FastForward (10 s on)
}

FAMILY = "Zapline Icons"
OUTPUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "Zapline.App", "Assets", "Fonts", "ZaplineIcons.ttf")
FIXED_TIMESTAMP = 3_800_000_000  # seconds since 1904-01-01 (2024): a fixed stamp keeps rebuilds byte-identical


def fetch(directory, base, sha256):
    paths = {}
    for extension in ("ttf", "json"):
        path = os.path.join(directory, f"{base}.{extension}")
        url = f"https://raw.githubusercontent.com/microsoft/fluentui-system-icons/{COMMIT}/fonts/{base}.{extension}"
        with urllib.request.urlopen(url) as response, open(path, "wb") as out:
            out.write(response.read())
        paths[extension] = path
    with open(paths["ttf"], "rb") as f:
        actual = hashlib.sha256(f.read()).hexdigest()
    if actual != sha256:
        sys.exit(f"{base}.ttf: SHA-256 {actual}, expected {sha256}")
    return paths


def main():
    with tempfile.TemporaryDirectory() as directory:
        fonts = {}
        for style, (base, sha256) in SOURCES.items():
            paths = fetch(directory, base, sha256)
            font = TTFont(paths["ttf"])
            with open(paths["json"], encoding="utf-8") as f:
                codepoints = json.load(f)
            fonts[style] = (font, font.getBestCmap(), font.getGlyphSet(), codepoints)

        upem = fonts["regular"][0]["head"].unitsPerEm
        glyph_order = [".notdef"]
        cmap, glyphs, metrics = {}, {".notdef": TTGlyphPen(None).glyph()}, {".notdef": (upem, 0)}
        for codepoint, (style, name) in sorted(ICONS.items()):
            font, best_cmap, glyph_set, codepoints = fonts[style]
            if font["head"].unitsPerEm != upem:
                sys.exit(f"{style} font has another em size")
            key = f"ic_fluent_{name}_24_{style}"
            if key not in codepoints:
                sys.exit(f"{key} is not in the {style} font")
            source = glyph_set[best_cmap[codepoints[key]]]
            pen = TTGlyphPen(glyph_set)
            source.draw(pen)
            glyph_name = f"{name}.{style}" if style == "filled" else name
            glyph_order.append(glyph_name)
            glyphs[glyph_name] = pen.glyph()
            bounds = BoundsPen(glyph_set)
            source.draw(bounds)
            metrics[glyph_name] = (upem, int(round(bounds.bounds[0])) if bounds.bounds else 0)
            cmap[codepoint] = glyph_name

        builder = FontBuilder(upem, isTTF=True)
        builder.setupGlyphOrder(glyph_order)
        builder.setupCharacterMap(cmap)
        builder.setupGlyf(glyphs)
        builder.setupHorizontalMetrics(metrics)
        # The em box is the line box, as in Segoe Fluent Icons: a glyph centres in its TextBlock the same way.
        builder.setupHorizontalHeader(ascent=upem, descent=0)
        builder.setupNameTable({
            "familyName": FAMILY,
            "styleName": "Regular",
            "uniqueFontIdentifier": f"{FAMILY} (fluentui-system-icons {COMMIT[:10]})",
            "fullName": FAMILY,
            "psName": FAMILY.replace(" ", ""),
            "copyright": "Glyphs: Copyright (c) 2020 Microsoft Corporation (Fluent UI System Icons, MIT License)",
            "licenseDescription": "MIT License",
        })
        builder.setupOS2(sTypoAscender=upem, sTypoDescender=0, sTypoLineGap=0, usWinAscent=upem, usWinDescent=0)
        builder.setupPost()
        builder.font["head"].created = FIXED_TIMESTAMP
        builder.font["head"].modified = FIXED_TIMESTAMP
        builder.font.recalcTimestamp = False
        os.makedirs(os.path.dirname(OUTPUT), exist_ok=True)
        builder.save(OUTPUT)
        print(f"{os.path.normpath(OUTPUT)}: {len(cmap)} icons, {os.path.getsize(OUTPUT)} bytes")


if __name__ == "__main__":
    main()

# Application icon

`icon-source.svg` is the editable source: a blue rounded input key with a white
three-bar voice waveform. Its simple silhouette stays clear in the Windows
notification area, without small lettering, reflections or a glass frame.

Run `tools\create-icon.ps1` to regenerate `icon-source.png` and the nine ICO sizes:
16, 20, 24, 32, 40, 48, 64, 128 and 256 pixels. The source uses only filled rounded
rectangles so the renderer needs no external tools.

Inspect the 16, 20, 24 and 32 px frames on light and dark backgrounds after
changing the source. The rounded outside corners must retain real transparency.

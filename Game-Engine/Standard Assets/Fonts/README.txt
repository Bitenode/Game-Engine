Default UI font
===============

UIText loads Standard Assets/Fonts/Default.fnt when FontPath is empty.
This folder ships Default.fnt + Default.png. If they are missing at runtime,
DefaultFontGenerator writes them into Assets/Standard Assets/Fonts on first text draw.

# -*- mode: python ; coding: utf-8 -*-

import os
from pathlib import Path
import re
import ssl

from PIL import Image, ImageDraw
from PyInstaller.utils.win32.versioninfo import (
    FixedFileInfo, StringFileInfo, StringStruct, StringTable, VarFileInfo, VarStruct, VSVersionInfo,
)

NAME = 'TFT AUTO-ACCEPT'

# Algunos runtimes incluyen una lista adicional de certificados rechazados
# que SSLContext carga junto a ssl.py. Conservarla al empaquetar; el Python
# oficial no necesita este recurso.
ssl_resource = Path(ssl.__file__).with_name('codex-rejected-cas.pem')
ssl_data = [(str(ssl_resource), '.')] if ssl_resource.is_file() else []

# Versión del release (la calcula el workflow) o la base del archivo VERSION.
version = os.environ.get('TFT_AUTO_ACCEPT_VERSION') or Path(SPECPATH, 'VERSION').read_text().strip()
if not re.fullmatch(r'\d+\.\d+\.\d+', version):
    raise SystemExit(f'Versión no válida: {version!r}')
numbers = tuple(int(part) for part in version.split('.')) + (0,)

# Datos de versión e icono propio: sin ellos el EXE queda igual que cualquier
# otro de PyInstaller y los antivirus lo marcan con más facilidad.
version_info = VSVersionInfo(
    ffi=FixedFileInfo(filevers=numbers, prodvers=numbers),
    kids=[
        StringFileInfo([StringTable('040a04b0', [
            StringStruct('CompanyName', NAME),
            StringStruct('FileDescription', NAME),
            StringStruct('FileVersion', version),
            StringStruct('InternalName', NAME),
            StringStruct('OriginalFilename', f'{NAME}.exe'),
            StringStruct('ProductName', NAME),
            StringStruct('ProductVersion', version),
        ])]),
        VarFileInfo([VarStruct('Translation', [0x040A, 1200])]),
    ],
)

# Mismo dibujo que el icono de la bandeja en estado activo.
icon_path = Path(workpath, 'icon.ico')
icon_path.parent.mkdir(parents=True, exist_ok=True)
image = Image.new('RGBA', (256, 256), (0, 0, 0, 0))
drawing = ImageDraw.Draw(image)
drawing.rounded_rectangle((12, 12, 244, 244), radius=48, fill='#212121')
drawing.line((64, 132, 108, 176, 196, 80), fill='#4caf50', width=28, joint='curve')
image.save(icon_path, sizes=[(16, 16), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])

# Módulos que el programa no usa. Pillow solo dibuja los iconos de la bandeja,
# así que sobran sus formatos de imagen y fuentes. Menos archivos que extraer
# en cada arranque y un EXE más pequeño.
EXCLUDES = [
    'PIL._avif', 'PIL._webp', 'PIL._imagingft', 'PIL._imagingcms', 'PIL._imagingmath',
    'PIL._imagingmorph', 'PIL._imagingtk', 'PIL.ImageTk', 'PIL.ImageQt', 'PIL.ImageShow',
    'asyncio', 'multiprocessing', 'concurrent', 'unittest', 'pydoc', 'pydoc_data', 'xml',
    'tarfile', 'argparse', 'setuptools', 'pkg_resources', 'packaging', '_distutils_hack',
]

a = Analysis(
    [f'{NAME}.py'],
    pathex=[],
    binaries=[],
    datas=ssl_data,
    hiddenimports=['pystray._win32'],
    hookspath=[],
    hooksconfig={},
    runtime_hooks=[],
    excludes=EXCLUDES,
    noarchive=False,
    optimize=0,
)
# Tcl solo usa sus zonas horarias en el comando clock, que Tk no necesita.
# Son más de 600 archivos pequeños.
a.datas = [entry for entry in a.datas
           if Path(entry[0]).parts[:2] != ('_tcl_data', 'tzdata')]
pyz = PYZ(a.pure)

exe = EXE(
    pyz,
    a.scripts,
    a.binaries,
    a.datas,
    [],
    name=NAME,
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    # UPX es una de las causas más comunes de falsos positivos.
    upx=False,
    upx_exclude=[],
    runtime_tmpdir=None,
    console=False,
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
    icon=str(icon_path),
    version=version_info,
)

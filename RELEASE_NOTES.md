# TFT AUTO-ACCEPT: Menos falsos positivos del antivirus

- Corregido: Windows Defender podía borrar el EXE descargado al detectarlo como `Trojan:Win32/Cloxer`. Es un falso positivo habitual en programas de Python empaquetados con PyInstaller.
- El EXE del release se genera ahora con un cargador de PyInstaller compilado desde su código fuente, en lugar del precompilado que comparten muchos programas maliciosos.
- El EXE incluye nombre, descripción y versión en sus propiedades, y su propio icono (el tick verde de la bandeja) en lugar del de PyInstaller. Se desactiva UPX.
- Sin cambios en el funcionamiento: aceptación solo por API interna, espera fija de un segundo, pausa durante la partida y cierre de sus procesos sin cerrar TFT.

Si Windows todavía lo marca, ve a Seguridad de Windows > Protección antivirus y contra amenazas > Historial de protección, abre la detección de `TFT.AUTO-ACCEPT.exe` y elige **Permitir en el dispositivo**. Comprueba antes que la suma SHA256 coincide con la publicada.

Descarga `TFT-AUTO-ACCEPT.zip` y extrae `TFT AUTO-ACCEPT.exe`. No requiere instalar Python. Se conservan los releases anteriores y se publican sumas SHA256.

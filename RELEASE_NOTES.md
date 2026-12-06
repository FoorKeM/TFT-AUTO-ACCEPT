# TFT AUTO-ACCEPT: Más ligero y rápido

- Abre en 1,1 s en vez de unos 3 s y usa unos 12 MB menos de memoria (24,5 MB privados en vez de 37 MB). El EXE pasa de 22,1 MB a 12,6 MB.
- Las conexiones usan el cliente HTTPS de la biblioteca estándar de Python en lugar de requests. Mantiene las mismas garantías: TLS verificado con los certificados de Windows para los servidores de Riot, sin proxies, sin redirecciones y sin reintentos. Reutiliza la conexión, así que la comprobación antes de aceptar tarda menos.
- El EXE ya no incluye partes de Pillow, módulos de Python ni zonas horarias de Tcl que el programa no usa: al abrirse extrae 347 archivos en vez de 975.
- Sin cambios en el funcionamiento: aceptación solo por API interna, espera fija de un segundo, un envío por confirmación, pausa durante la partida y cierre de sus procesos sin cerrar TFT.

Comprobado con consultas de lectura contra Riot Client y el servidor de Riot. Las aceptaciones de las pruebas automatizadas son simuladas.

Descarga `TFT-AUTO-ACCEPT.zip` y extrae `TFT AUTO-ACCEPT.exe`. No requiere instalar Python. Se conservan los releases anteriores y se publican sumas SHA256.

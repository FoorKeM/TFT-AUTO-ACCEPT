# TFT AUTO-ACCEPT: Conexión más rápida y código más simple

- Conexión con Riot Client sin PowerShell: el puerto y la clave de su API local se leen de su archivo `lockfile`. Antes se abría un PowerShell oculto para leer la línea de comandos de otro proceso. Ahora conecta en unas centésimas de segundo, no crea procesos auxiliares y evita un comportamiento que los antivirus vigilan.
- Aceptación algo más rápida con el cliente nuevo de TFT: en la cola se revisa el registro cada medio segundo (antes, cada segundo) y no se repite una consulta que ya se sabe que falla. La espera fija de un segundo no cambia.
- Código más simple: se quitaron imports y una función sin uso, y las validaciones de identificadores y de la party TFT están ahora en un solo sitio.
- Sin cambios en el resto: aceptación solo por API interna, un envío por confirmación, pausa durante la partida y cierre de sus procesos sin cerrar TFT.

Comprobado en un equipo con TFT abierto, solo con consultas de lectura: conexión con Riot Client y lectura de la autorización de TFT en 0,06 s, sin procesos auxiliares. Las aceptaciones de las pruebas automatizadas son simuladas.

Descarga `TFT-AUTO-ACCEPT.zip` y extrae `TFT AUTO-ACCEPT.exe`. No requiere instalar Python. Se conservan los releases anteriores y se publican sumas SHA256.

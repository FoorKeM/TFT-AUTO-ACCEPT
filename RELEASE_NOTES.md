# TFT AUTO-ACCEPT: Solo el cliente nuevo de TFT

- Retirado el soporte para jugar TFT desde el cliente de League of Legends (API LCU). TFT ya funciona con su propio cliente (`TFTClient.exe`) y ese código no se usaba.
- Con eso desaparecen la búsqueda de credenciales de LoL, el último uso de PowerShell, la espera del proceso `League of Legends.exe` y las fases que solo existían en LoL. El programa tiene unas 350 líneas menos, y las pruebas, unas 390 menos.
- Sin cambios para el cliente de TFT: aceptación solo por API interna, espera fija de un segundo, un envío por confirmación, confirmación del servidor, pausa durante la partida y cierre de sus procesos sin cerrar TFT.

Descarga `TFT-AUTO-ACCEPT.zip` y extrae `TFT AUTO-ACCEPT.exe`. No requiere instalar Python. Se conservan los releases anteriores y se publican sumas SHA256.

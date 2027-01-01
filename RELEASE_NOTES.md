# TFT AUTO-ACCEPT: Reescrito en C# y compatible con TFT 19.2

- **Vuelve a conectar con TFT actualizado.** TFT 19.2 dejó de escribir en su registro un dato que usaban las versiones anteriores. Ahora se obtiene de Riot Client.
- **Más ligero:** un EXE de 0,1 MB en vez de 12,6 MB, un solo proceso en vez de dos y 37 MB de memoria en vez de 59 MB. No extrae archivos ni requiere instalar nada en Windows 11 ni en Windows 10 desde la versión 1903.
- **Se cierra con TFT:** unos 10 segundos después de cerrar el juego, salvo que TFT vuelva a abrirse.
- **Una sola ventana:** abrirlo dos veces muestra la que ya existe.
- Al cerrar la sesión de Windows sale sin preguntar.
- Sin cambios en lo demás: aceptación solo por API interna, cualquier cola, espera fija de un segundo, un envío por confirmación, pausa durante la partida y bandeja.

Comprobado en dos prácticas reales de Tictoco: un envío en cada una, confirmación del servidor, pausa y reanudación. Las demás pruebas son simuladas. Falta probarlo con escalado de pantalla al 125 % o 150 %.

Descarga `TFT-AUTO-ACCEPT.zip` y extrae `TFT AUTO-ACCEPT.exe`. Si tienes la versión anterior, ciérrala antes. Se conservan los releases anteriores y se publican sumas SHA256.

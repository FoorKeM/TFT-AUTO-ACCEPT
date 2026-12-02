# TFT AUTO-ACCEPT: Compatibilidad con el cliente de TFT actualizado

- Corregido: con el nuevo lanzador de TFT (`TFTClient.exe`), la consulta del jugador podía responder `400 PARTY_NOT_FOUND` aunque hubiera una party TFT activa. La aplicación no llegaba a conectar y mostraba «El cliente devolvió un error HTTP».
- Ante ese error, valida la membresía TFT propia con la notificación de parties que el juego recibe y anota en su registro. Después comprueba esa party con el mismo token antes de aceptar. Si los datos son ajenos, ambiguos o están desactualizados, no se acepta.
- Nuevo: la ventana muestra «Aceptada. Confirmado por el servidor.» cuando el servidor de Riot registra la aceptación. TFT no actualiza su propio aviso ante una aceptación por API y puede seguir mostrando el contador hasta la pantalla de carga; la partida ya está aceptada.
- Nuevo: si otro jugador no acepta y el servidor te devuelve a la cola, la ventana muestra «Otro jugador no aceptó. Buscando de nuevo...». El aviso de TFT puede quedarse en 0 hasta la siguiente partida.
- Más robusto: durante la partida, si Windows no avisa de cambios en el registro de TFT, la aplicación lo vuelve a leer cada 15 segundos (lectura local, sin consultas de red). En una prueba anterior quedó en pausa al volver a la sala; ese caso ya no la deja bloqueada.
- Sin cambios en el resto: aceptación solo por API interna, espera fija de un segundo, un envío por confirmación, pausa nativa durante la partida y cierre de sus procesos sin cerrar TFT.

Prueba real con el EXE en una práctica de Tictoco (cola 1220), con TFT ya abierto: un único envío a los 2,4 s del aviso, confirmación del servidor 0,5 s después, pausa al entrar a la partida, reanudación automática al terminar y cierre de sus dos procesos sin cerrar TFT. Las aceptaciones de las pruebas automatizadas son simuladas.

Descarga `TFT-AUTO-ACCEPT.zip` y extrae `TFT AUTO-ACCEPT.exe`. No requiere instalar Python. Se conservan los releases anteriores y se publican sumas SHA256.

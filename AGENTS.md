# TFT AUTO-ACCEPT

- Nombre visible de la ventana y del ejecutable: `TFT AUTO-ACCEPT`.
- El programa está en C# 10 para .NET Framework 4.8 (WinForms) desde el 1 de enero de 2027, sin paquetes externos. Reemplazó a la versión en Python (última: v1.0.18).
- El repositorio es público. No introducir nombres personales, rutas de un equipo concreto, datos de cuentas ni credenciales reales en fuentes, fixtures, artefactos o metadatos de commits.
- Usar el nombre `TFT AUTO-ACCEPT` y el correo noreply propio del dueño (`24626182+FoorKeM@users.noreply.github.com`) en los commits. No usar `noreply@users.noreply.github.com`: GitHub lo asocia a una cuenta ajena llamada `noreply`. No añadir líneas `Co-Authored-By` ni otras coautorías: el usuario no quiere más contribuidores que el dueño. Resolver las rutas locales a partir del sistema de cada usuario.
- Mantener la aceptación para cualquier cola; no añadir filtros por juego sin una nueva indicación del usuario.
- Mantener una espera fija de 1 segundo, sin slider ni aleatoriedad.
- Al pulsar la X, preguntar si se desea salir u ocultar en la bandeja; ocultar conserva el estado activo/desactivado del bot.
- El usuario pidió el 1 de enero de 2027 que el programa se cierre al cerrarse TFT. Solo si antes lo vio abierto, con aviso nativo del proceso y 10 segundos de margen por si TFT se reinicia; también desactivado o en la bandeja.
- Conservar la ventana compacta. En la bandeja, ofrecer Activar/Desactivar según el estado, Mostrar y Salir; tick verde al activar y X roja al desactivar.
- Preservar el reposo sin consultas de red y verificar que Salir termine los hilos, los procesos auxiliares y el proceso del EXE; no terminar el cliente del juego.
- Durante la partida, suspender las consultas mediante una espera nativa cancelable. Reanudar al terminar solo si la misma activación sigue vigente; respetar desactivación manual y salida. No sondear mientras esa espera está activa.
- El usuario retiró el 5 de diciembre de 2026 el adaptador del cliente de LoL (LCU, LeagueClientUx, espera de League of Legends.exe): ya no se usa. No volver a añadirlo sin una nueva indicación.
- `build.ps1` compila, ejecuta todas las pruebas y genera el ejecutable en `dist`.
- Mantener una sola instancia: abrir otra copia muestra la ventana existente.
- El servidor de TFT se pide a Riot Client (`lol.client_settings.league_edge.url`). No volver a leerlo del registro del juego: TFT 19.2 dejó de escribirlo.
- Automatizar las pruebas unitarias con respuestas simuladas o consultas de lectura. La autorización explícita del 14 de noviembre permite iniciar y aceptar una práctica de Tictoco (cola 1220) para validar la integración real. No extender esa prueba a otras colas.
- Cada actualización publicada en `main` genera un release mediante `.github/workflows/release.yml`. Comprobar su resultado antes de dar una publicación por terminada.
- No subir entornos virtuales, registros, credenciales ni carpetas de compilación. Los ejecutables se distribuyen como adjuntos de releases.
- No reemplazar ni eliminar releases anteriores para publicar una modificación; crear la siguiente versión.

- El programa final debe aceptar únicamente por API interna; no incorporar ratón, teclado, capturas ni OCR. El 14 de noviembre el usuario autorizó control de pantalla solo para investigar y ratificó esta restricción para el programa. Puede iniciarse y rechazarse una cola de prueba autorizada, además de la aceptación de práctica expresamente autorizada.
- TFT independiente: recuperar desde la API local de Riot Client la autorización `/rso-auth/v2/authorizations/teamfighttactics-client`. Si falta, crear una autorización OAuth independiente con el clientId observado y keepAlive=false, sin crear sesiones de juego GAPS ni cambiar la autenticación global. Mantener tokens únicamente en RAM. No utilizar ni volver a introducir proxy SDK, WAMP, preparación YAML ni cache de funnel.
- En el TFT independiente, la pausa usa cambios del registro y cierre del proceso mediante notificaciones nativas; lobby y partida comparten proceso. Evitar consultas de API durante la partida.
- Ejecutar los diagnósticos gráficos del EXE en un escritorio aislado para no interrumpir el juego del usuario.

- Si el POST del TFT independiente queda incierto, no reenviarlo usando un DTO AFK anterior: el registro local no confirma de forma fiable una aceptación externa. Conservar la deduplicación al desactivar/reactivar.
- El usuario exige poder abrir y activar el programa con TFT ya iniciado, sin tener que reiniciarlo. Utilizar la sesión de juego existente sin crear otra ni terminar el cliente; una autorización OAuth independiente no es una nueva sesión de juego. Mantener también la espera nativa de arranque para cuando el juego está ausente.

- Validar cuenta propia y membresía TFT en `player.parties[]` mediante puuid, partyId y partyProduct=tft, aunque currentParty seleccione LoL. La exclusión anterior de RSO basada solo en currentParty fue un falso positivo corregido. Conservar la comprobación compatible de currentParty TFT cuando corresponda; no presentar una party LoL como TFT.
- La versión en C# aceptó dos prácticas 1220 con TFT ya iniciado, un envío en cada una, con pausa y reanudación. Las simulaciones y las pruebas reales deben describirse por separado.
- El uso normal inicia únicamente la aceptación; el usuario inicia la búsqueda. Las acciones de inicio/cancelación/rechazo durante investigación no deben convertirse en acciones automáticas nuevas del producto sin otra indicación.
- Leer las credenciales locales de Riot Client de su `lockfile` en `%LOCALAPPDATA%`. No volver a abrir PowerShell para leer líneas de comandos de otros procesos.

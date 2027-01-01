# Plan de migración a C#

Rama: `migracion-csharp`. La versión publicada sigue siendo la de Python hasta completar la fase 7.

## Objetivo

Un solo EXE pequeño para Windows 10/11 x64, sin instalar nada, sin extraer archivos y con un solo proceso. Usa .NET Framework 4.8, incluido en Windows 11 y en Windows 10 desde la versión 1903.

## Qué no cambia

- Acepta solo por la API interna: sin ratón, teclado, capturas ni OCR.
- Cualquier cola, espera fija de 1 segundo y un envío por confirmación. Un envío incierto no se repite.
- Ventana de 260 × 160, desactivada al abrir. La X pregunta Ocultar, Salir o Cancelar.
- Bandeja con Activar/Desactivar, Mostrar y Salir; tick verde o X roja.
- Sin consultas de red desactivado ni durante la partida. Se puede abrir con TFT ya iniciado.
- Tokens solo en memoria. Salir no cierra TFT.
- El registro propio conserva su carpeta y su formato.

## Qué mejora

- **Instancia única:** abrirlo otra vez muestra la ventana que ya existe.
- **Sin sondeo de la interfaz:** el trabajador avisa a la ventana solo cuando hay un cambio.
- **Bandeja sin hilo propio:** el icono vive en el hilo de la ventana y vuelve a aparecer si se reinicia el Explorador.
- **Cierre de sesión de Windows:** el programa sale sin preguntar.
- **Cierre con TFT:** si TFT se cierra, el programa sale solo tras 10 segundos, salvo que TFT vuelva a abrirse. Usa un aviso nativo, sin sondeo.
- **Escalado de pantalla:** texto nítido al 125 % o 150 %.

## Equivalencias

| Python | C# (`src/TftAutoAccept`) |
| --- | --- |
| `client_types.py` | `ClientTypes.cs`, `Json.cs` |
| `http_client.py` | `HttpsSession.cs` |
| `riot_auth.py` | `RiotClientAuth.cs` |
| `tft_backend.py` | `TftBackendClient.cs` |
| `tft_log.py` | `TftLog.cs` |
| `windows_process.py` | `Native.cs`, `DirectoryWait.cs` |
| `standalone_tft.py` | `StandaloneTftClient.cs` |
| Trabajador de `TFT AUTO-ACCEPT.py` | `AcceptEngine.cs` |
| Ventana y bandeja | `MainForm.cs`, `CloseDialog.cs`, `StatusIcons.cs`, `SingleInstance.cs` |
| `runtime_check.py`, `ui_check.py` | `Diagnostics.cs` |
| `tests/` | `tests/TftAutoAccept.Tests` |

No hay paquetes externos en el programa ni en las pruebas. Se compila con el SDK de .NET y las bibliotecas que trae Windows.

## Fases

Cada fase termina con sus pruebas aprobadas.

1. **Base:** proyecto, versión, icono y ejecutor de pruebas.
2. **Conexión:** JSON, HTTPS, autorización de Riot Client, servidor de TFT y registro de TFT.
3. **Trabajador:** activación, espera, aceptación única, pausa y reconexión, con reloj simulado.
4. **Ventana:** interfaz, bandeja, instancia única y salida.
5. **EXE:** diagnósticos en un escritorio aislado, procesos residuales, consumo, privacidad y conexión real de solo lectura.
6. **Prueba real:** práctica de Tictoco (cola 1220) con el usuario, y después otro PC.
7. **Cambio definitivo:** retirar Python, actualizar `build.ps1`, el workflow, README y AGENTS, y publicar la versión nueva. Los releases anteriores se conservan.

## Estado (1 de enero de 2027)

Fases 1 a 5 terminadas. De la 6 faltan la salida con TFT abierto y otro PC. La 7 está pendiente.

| | Python 1.0.18 | C# |
| --- | --- | --- |
| EXE | 12,6 MB | 0,1 MB |
| Procesos | 2 | 1 |
| Apertura | 1,1 s | 0,5 a 0,7 s |
| Memoria en uso / privada | 59 / 24,5 MB | 37 / 24 MB |
| CPU en cola o en partida | menos del 1 % de un núcleo | sin consumo medible en 8 s |

Las cifras de Python son de diciembre de 2026 en el mismo equipo. Las de C# usan un cliente simulado.

- 146 pruebas y 15 comprobaciones del EXE: `build-csharp.ps1`.
- **Cambio de TFT 19.2:** el juego dejó de escribir en su registro el servidor de la cuenta. Ahora se pide a la API local de Riot Client (`/client-config/v2/config/lol.client_settings.league_edge.url`). La v1.0.18 de Python lee la línea que ya no existe.
- **Prueba real, práctica de Tictoco (cola 1220), con TFT ya abierto:** un solo envío a los 2,0 s de aparecer el aviso, confirmación del servidor 0,5 s después, pausa al empezar la partida, reanudación 0,2 s después de terminar y nueva conexión con el servidor.
- Sin comprobar: escalado de pantalla al 125 % o 150 % y otro PC.

## Criterios para sustituir la versión Python

- Cada comportamiento cubierto por las pruebas de Python tiene su prueba en C#, salvo los que desaparecen con el diseño (hilo de bandeja, sondeo de Tk, importación de módulos).
- Ningún POST se repite, tampoco dentro de la biblioteca HTTPS. Se comprueba con un servidor local que corta la conexión.
- Memoria, tamaño y tiempo de apertura medidos en el mismo equipo, no mayores que en Python.
- Una aceptación real con un solo envío, pausa al empezar la partida, reanudación al terminar y salida limpia.

## Vuelta atrás

`main` no se toca hasta la fase 7. Si algo falla después, la v1.0.18 sigue disponible en los releases y su código en la etiqueta `v1.0.18`.

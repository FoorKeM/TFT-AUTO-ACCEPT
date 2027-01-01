# TFT AUTO-ACCEPT

Autoaceptador de Windows con ventana compacta y bandeja. Utiliza la API interna de Riot Client y TFT, sin mover el ratón, pulsar teclas, capturar pantalla ni usar OCR. Puede conectarse con TFT ya abierto; no necesita reiniciarlo ni observar su arranque. Acepta cualquier cola, sin filtros de modalidad. Solo funciona con el cliente propio de TFT (`TFTClient.exe`); el adaptador para jugar TFT desde el cliente de LoL se retiró en diciembre de 2026.

El código es público. El ejecutable se distribuye en la sección **Releases** de este repositorio.

## Uso

1. Descarga `TFT-AUTO-ACCEPT.zip` y extrae `TFT AUTO-ACCEPT.exe`. No hay que instalar nada: usa .NET Framework 4.8, incluido en Windows 11 y en Windows 10 desde la versión 1903. GitHub normaliza el EXE directo como `TFT.AUTO-ACCEPT.exe`.
2. Abre el autoaceptador y pulsa **Activar**. Puedes hacerlo antes o después de abrir TFT, con tu sesión de Riot iniciada.
3. Inicia la búsqueda desde TFT. Ante una confirmación pendiente, espera **1 segundo**, la vuelve a comprobar y envía la aceptación interna. Puedes dejarlo en la bandeja; TFT no necesita estar en primer plano.
4. **Desactivar** cancela las esperas. La X pregunta **Ocultar en bandeja**, **Salir** o **Cancelar**. Ocultar conserva el estado. La bandeja ofrece Activar/Desactivar, Mostrar y Salir, con tick verde o X roja.

Si cierras TFT, el programa se cierra unos 10 segundos después, salvo que TFT vuelva a abrirse, por ejemplo al actualizarse. Solo ocurre si antes lo vio abierto: puedes abrir el programa primero. Abrirlo dos veces muestra la ventana que ya existe.

La ventana mide 260 × 160 y comienza desactivada. La aplicación no inicia búsquedas ni reinicia el juego durante su uso normal.

## Conexión interna

La aplicación lee el puerto y la clave de la API local de Riot Client en su archivo `lockfile` (`%LOCALAPPDATA%\Riot Games\Riot Client\Config`), sin abrir PowerShell ni leer otros procesos, y consulta la autorización específica de `teamfighttactics-client`. Si falta, solicita una autorización OAuth independiente para la sesión ya iniciada, con `keepAlive: false`. No pide tu contraseña ni crea otra sesión de juego; conserva la autenticación global de Riot Client.

El servidor de TFT de la cuenta también lo indica Riot Client. Hasta la v1.0.18 se leía del registro del juego, pero TFT 19.2 dejó de escribirlo.

Antes de aceptar, consulta el jugador propio y comprueba su membresía TFT. La API puede mostrar una party de LoL en `currentParty` y, al mismo tiempo, la membresía correcta de TFT en `parties[]`; se valida esta última sin confundir ambos productos.

Con el cliente de TFT actualizado en diciembre de 2026 (lanzador `TFTClient.exe`), esa consulta puede responder `PARTY_NOT_FOUND` aunque el juego tenga su party TFT activa. En ese caso se usa la membresía propia que el juego recibe del servicio de parties y anota en su registro (PUUID propio, `partyId` y `partyProduct: tft`). Después se comprueba con el mismo token que esa party existe y es accesible. Si falta o no coincide, no se acepta. Mientras la conexión siga abierta, las siguientes aceptaciones van directamente a esa comprobación y se ahorran la consulta que ya se sabe que falla.

Los tokens permanecen en RAM. Las conexiones usan el cliente HTTPS de .NET Framework (`HttpsSession.cs`), sin paquetes externos. Las remotas verifican TLS con los certificados de Windows y no usan proxies, redirecciones ni reintentos automáticos; cada respuesta se limita a 1 MB. La conexión local se limita a 127.0.0.1. El programa final prescinde del proxy SDK del juego, de la preparación YAML, de WAMP y de la cache de funnel.

## Privacidad

Cada copia utiliza la sesión de Riot iniciada en el equipo donde se ejecuta. El código y el EXE no incluyen credenciales, identificadores de cuenta, nombres de jugador ni rutas personales del desarrollador. Los ejemplos de las pruebas son ficticios.

No hay telemetría, actualizaciones automáticas ni envíos a servidores del proyecto. La aplicación solo hace peticiones al Riot Client local y a los servicios HTTPS de Riot autorizados por el código. No abre un servidor de acceso remoto ni instala servicios o controladores.

Las credenciales no se guardan en archivos propios. El registro local contiene fechas, estados y tipos de error, con rotación; no guarda tokens ni identificadores de cuenta y no se envía. Los diagnósticos omiten el texto arbitrario de las excepciones para evitar copiar datos sensibles.

Descarga el ejecutable de los releases de este repositorio y comprueba las sumas SHA256 publicadas. El EXE no está firmado. Es un solo archivo de unos 100 KB que no extrae otros ni inicia más procesos, lo que reduce los falsos positivos de los antivirus. Si Windows Defender aun así lo bloquea, puedes permitirlo desde **Historial de protección** después de comprobar la suma SHA256. El código fuente y los tests permiten revisar el comportamiento; la revisión no constituye una garantía absoluta frente a cualquier vulnerabilidad.

## Confirmaciones y errores

El estado del lobby se obtiene del registro incremental de TFT. Solo un aviso reciente y pendiente permite actuar. Antes del POST se revalidan activación, fase, identidad de la confirmación y respuestas manuales registradas, también después de consultar la identidad de la cuenta.

Tras aceptar, el servidor envía al juego el nuevo estado del emparejamiento por RMS (`afkReady: true` o `CHAMPION_SELECT` para la misma partida) y TFT lo anota en su registro. La ventana lo muestra como «Aceptada. Confirmado por el servidor.». El aviso propio de TFT solo cambia cuando se pulsa dentro del juego, por eso puede seguir mostrando el contador hasta la pantalla de carga aunque la partida ya esté aceptada.

En colas con más jugadores, si otro jugador no acepta, el servidor devuelve a la cola a quienes sí aceptaron. La ventana lo indica con «Otro jugador no aceptó. Buscando de nuevo...». El aviso de TFT puede quedarse en 0 hasta la siguiente partida encontrada.

Se permite un solo envío por confirmación del TFT independiente. Si queda incierto por timeout o desconexión, no se repite basándose en un estado anterior. Aparece un aviso para revisar el juego. Desactivar/reactivar no permite duplicar ese intento; una confirmación posterior tiene su propia identidad.

Si la petición agota el tiempo antes de enviarse la aceptación, se vuelve a comprobar la confirmación y se permite un segundo intento.

## Consumo, pausa y cierre

Desactivado no consulta al cliente. En cola revisa el registro local cada medio segundo; en la sala, cada segundo. Durante la partida cierra sus conexiones y espera cambios del registro o cierre del proceso mediante notificaciones nativas cancelables. Si no llega ningún aviso en 15 segundos, relee localmente el final del registro, sin consultas de red; si así detecta el fin de la partida, lo anota en su registro. Al volver al lobby reanuda solo si sigue vigente la misma activación.

Cuando falta el cliente, una espera de archivo permite detectar su arranque. El cierre de TFT también llega como aviso nativo de Windows. Los textos e iconos solo se actualizan al cambiar. No se promete consumo nulo.

Salir cancela las esperas, cierra HTTP y libera los handles propios. Al cerrar la sesión de Windows sale sin preguntar. Se conserva un límite de cinco segundos si un hilo no responde. Una petición ya iniciada puede terminar; no habilita nuevas aceptaciones ni sobrescribe «Desactivado». El programa no termina TFT.

Los registros propios están en `%LOCALAPPDATA%\TFT AUTO-ACCEPT\logs\TFT AUTO-ACCEPT.log`, con 1 MB por archivo y dos copias. No contienen tokens, encabezados de autorización ni respuestas completas del cliente.

## Validación y alcance

Las pruebas automatizadas cubren autenticación, HTTP, membresías, cancelación, deduplicación, pausa nativa y cierre; las peticiones de aceptación de esas pruebas están simuladas.

Con autorización del usuario se realizaron pruebas reales en la práctica de Tictoco, cola 1220:

- **Versión actual en C#, enero de 2027, TFT 19.2:** con TFT ya abierto aceptó dos prácticas, con un solo envío en cada una y confirmación del servidor en medio segundo. Entró en pausa durante las partidas y se reanudó sola en ambas.
- Las versiones anteriores en Python validaron la autorización de Riot Client y el mismo contrato de aceptación.

Sin comprobar todavía: escalado de pantalla al 125 % o 150 % y variedad de equipos.

Detalles: [NEW_CLIENT.md](NEW_CLIENT.md). Consumo y verificación: [PERFORMANCE.md](PERFORMANCE.md). Auditoría: [AUDIT.md](AUDIT.md).

## Desarrollo

C# 10 para .NET Framework 4.8 y WinForms, sin paquetes externos en el programa ni en las pruebas. Requiere Windows 10/11 x64 y el SDK de .NET (probado con el 10); compila con las bibliotecas que trae Windows.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

`build.ps1` compila, ejecuta las pruebas, comprueba el EXE final y guarda una copia del ejecutable anterior antes de sustituirlo en `dist`. Las comprobaciones del EXE usan escritorios de Windows propios que nunca se muestran: ventana, bandeja, instancia única, consumo, salida y ausencia de procesos residuales.

Para ejecutar solo algunas pruebas después de compilar, indica parte de su nombre:

```powershell
.\.build-tmp\bin\TftAutoAccept.Tests\Release\net48\TftAutoAccept.Tests.exe GamePause
```

| Archivo de `src/TftAutoAccept` | Contenido |
| --- | --- |
| `AcceptEngine.cs` | Trabajador: espera, aceptación única, pausa y reconexión |
| `StandaloneTftClient.cs`, `TftBackendClient.cs` | Conexión con TFT y envío de la aceptación |
| `RiotClientAuth.cs`, `HttpsSession.cs`, `Json.cs` | Riot Client local, HTTPS y JSON |
| `TftLog.cs`, `DirectoryWait.cs`, `GameExit.cs`, `Native.cs` | Registro del juego y avisos de Windows |
| `MainForm.cs`, `CloseDialog.cs`, `StatusIcons.cs`, `SingleInstance.cs` | Ventana, bandeja e instancia única |
| `Diagnostics.cs` | Comprobaciones del EXE final |

Cada publicación en `main` genera un release nuevo con EXE, ZIP y SHA256, conservando los anteriores. La última versión en Python es la v1.0.18.

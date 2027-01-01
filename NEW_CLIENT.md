# TFT independiente: conexión con el juego ya abierto, 14 de noviembre de 2026

## Arquitectura final

La aplicación utiliza la API local de Riot Client para recuperar la autorización específica de TFT y la API remota de confirmación. Puede abrirse y activarse con TFT ya iniciado, sin reiniciar el cliente, capturar un evento de arranque ni crear otra sesión de juego.

El descubrimiento utiliza las credenciales locales de Riot Client, sin `wmic`. La autorización se consulta mediante:

```text
GET /rso-auth/v2/authorizations/teamfighttactics-client
```

Si todavía no existe, se solicita una autorización OAuth independiente para `clientId: teamfighttactics-client`, con `keepAlive: false`, dentro de la sesión ya autenticada. No se consumen claves de arranque ni se modifica la autorización predeterminada. No se pide contraseña ni se llama a la creación de sesiones GAPS.

La aplicación obtiene el token actual y lo conserva únicamente en RAM. HTTP local se limita a 127.0.0.1; HTTPS remoto verifica certificados. No hay proxies, redirecciones ni reintentos automáticos de POST.

## Falso positivo corregido en la auditoría

La investigación anterior descartó RSO porque el GET del jugador devolvía una `currentParty` de LoL distinta de la party de TFT. Esa conclusión era un falso positivo: se había utilizado un campo insuficiente para decidir la compatibilidad.

El objeto del jugador incluye `parties[]`. Con la autorización específica de TFT obtenida desde Riot Client se comprobó que esa lista contenía una membresía propia con `partyProduct: tft`, cuyo `partyId` coincidía con el registro nativo de TFT. La party predeterminada de LoL no invalida esa membresía.

La nueva validación comprueba el PUUID propio, los UUID de las membresías y su producto, y rechaza datos inválidos, miembros ajenos y duplicados. No transforma ni presenta una party de LoL como TFT. Conserva la validación anterior de `currentParty.product == tft` para respuestas compatibles que la acrediten directamente.

El token predeterminado del Riot Client y su autorización específica de TFT tampoco deben confundirse: en la prueba actual, el primero devolvió 403 y la autorización específica permitió leer la membresía TFT y aceptar una práctica.

## Cliente actualizado (2 de diciembre de 2026)

TFT se inicia ahora mediante `TFTClient.exe`, que lanza `TFTClient-Win64-Shipping.exe`. El juego gestiona internamente su autorización RSO; en Riot Client la autorización `teamfighttactics-client` aparece después de solicitarla con `keepAlive: false`, como ya hacía la aplicación. El formato de los eventos del lobby no cambió.

Con TFT en la sala y una party TFT propia activa, `GET /parties-ledge/v1/players/{puuid}` respondió `400 PARTY_NOT_FOUND` de forma persistente. El juego no utiliza esa consulta: actualiza su jugador mediante `PUT` y recibe el estado de parties por RMS (`parties/v1/notifications/tft`). Esa notificación contenía `parties[]` con la membresía propia `partyProduct: tft` y `currentParty.product: tft`.

Solo cuando el GET del jugador devuelve `PARTY_NOT_FOUND`, la aplicación hace lo siguiente:

1. Lee la última notificación RMS de parties del registro del juego. Exige un único PUUID propio coincidente, UUID válidos, sin duplicados ni miembros ajenos, y una sola membresía TFT, coherente con `currentParty` cuando esta es TFT. El payload no se conserva ni se registra.
2. Con el mismo token que enviará la aceptación, consulta `GET /parties-ledge/v1/parties/{partyId}/restrictions`. En la prueba de solo lectura respondió 200 para la party real y `400 PARTY_NOT_FOUND` para un identificador inventado.
3. Si cualquiera de los pasos falla, mantiene el error y no envía la aceptación.

`GET /parties-ledge/v1/parties/{partyId}` y otras variantes respondieron 403, por eso no se utilizan.

**Confirmación del servidor.** Tras la aceptación por API, el servidor envió por RMS `teambuilder/v1/tbdGameDtoV1/tft` con `phaseName: CHAMPION_SELECT` y el mismo `contextId` del `AFK_CHECK`. Con aceptación manual se observó lo mismo. La aplicación asocia ese `contextId` al aviso pendiente y solo muestra «confirmada» para el aviso que ella misma envió. El modal de TFT no reacciona a una aceptación externa: en la prueba siguió mostrando el contador hasta la carga, aunque la partida estaba confirmada desde los 2,1 s.

**Pausa.** En la primera prueba del día el EXE quedó en pausa tras volver a la sala y no anotó ningún error; Salir lo liberó correctamente. No se reprodujo: los avisos de Windows llegaron con cada escritura del registro en pruebas posteriores. Se añadió una relectura local cada 15 s mientras no llegan avisos, que anota cuándo detecta el fin de la partida sin aviso. La conexión real de solo lectura con TFT ya abierto quedó lista con esta validación; no se buscó ni aceptó ninguna partida en esa comprobación.

## TFT 19.2 (1 de enero de 2027)

El juego dejó de escribir en su registro las líneas `Query Start`, de donde la aplicación obtenía el servidor y la cuenta. Sin ellas la v1.0.18 no puede completar la conexión.

Riot Client conoce el servidor de la región de la cuenta y lo ofrece en su API local:

```text
GET /client-config/v2/config/lol.client_settings.league_edge.url
```

La respuesta se acepta solo si es una dirección HTTPS del dominio de Riot esperado. La cuenta sale de la autorización de Riot Client y se compara con la que el juego anota al recibir el estado de su sala. Los avisos del lobby y la confirmación por RMS no cambiaron.

## Contrato de confirmación

La ruta observada en el cliente y comprobada en las pruebas reales es:

```text
POST /team-builder-ledge/v3/indicateAfkReadiness
```

Cuerpo de aceptación:

```json
{"additionalInventoryJWT":"","afkReady":true,"initialSpellIds":[],"lastSelectedSkinIdByChampionId":{},"simplifiedInventoryJWT":""}
```

El rechazo usa la misma ruta con `afkReady: false`. Iniciar o cancelar la búsqueda mediante `startAction`/`stopAction` es una operación distinta de aceptar o rechazar su confirmación. La aplicación final solo acepta confirmaciones; el usuario inicia la búsqueda.

Antes de enviar, se consulta otra vez el jugador propio con el mismo token y se revalidan activación, fase y confirmación. Se conserva la espera fija de un segundo y el límite de un envío por confirmación.

Los callbacks `Accepted match` y `Declined match` del registro no confirman de forma fiable un POST externo. Una foto RMS anterior con `afkReady: false` tampoco demuestra que siga pendiente tras un timeout. Un envío incierto se muestra como tal y no se repite, incluso al desactivar/reactivar.

## Evidencia real y límites

El usuario autorizó aceptar prácticas de Tictoco, cola 1220, para validar la integración. Esa autorización no se extiende a aceptaciones de otras colas durante el desarrollo.

- Una búsqueda Normal y su rechazo por API respondieron 200; se comprobó la detención de la búsqueda. No se aceptó una partida Normal.
- El trabajador completo anterior, usando GAPS, realizó un único POST a los 1,548 segundos de detectar la confirmación. El cliente pasó a `InProgress`, el trabajador entró en pausa nativa y terminó limpiamente.
- Una prueba con la autorización específica recuperada desde Riot Client envió la aceptación, obtuvo 200 y comprobó el inicio de la práctica. Esta prueba acredita el camino RSO sin depender del funnel SDK.
- Las pruebas automatizadas utilizan respuestas simuladas para los POST y procesos/archivos auxiliares propios para las esperas nativas.

**Versión en C#:** el 1 de enero de 2027 aceptó dos prácticas 1220 con TFT ya iniciado, un envío en cada una y confirmación del servidor. Se pausó y reanudó en ambas.

**Última versión en Python:** se abrió con TFT ya iniciado, conectó sin cache del SDK ni reiniciar el cliente, aceptó automáticamente una práctica con un único envío y entró en pausa al comenzar. Salir terminó sus dos procesos y conservó abierto el mismo proceso de TFT. Las pruebas automatizadas, incluidas las de privacidad, también aprobaron.

## Vías retiradas

Durante la investigación se habilitó y comprobó un proxy local del SDK de TFT, se observó su funnel mediante WAMP y se obtuvo el token GAPS. Ese mecanismo dependía de conocer un identificador que no se pudo recuperar de forma general al conectar tarde.

La arquitectura final retira proxy SDK, preparación YAML, WAMP y cache de funnel. No requiere PyYAML ni websocket-client ni impone abrir el bot antes del juego. Los experimentos permanecen excluidos del repositorio; sus pasos no son instrucciones de instalación.

Los intentos visuales anteriores también se retiraron. El permiso de controlar la pantalla se utilizó solo durante la investigación. El programa final no utiliza ratón, teclado, capturas, OCR, memoria del juego ni inyección. Una lectura de memoria denegada se detuvo sin obtener bytes ni eludir protecciones.

Referencias de contexto: [documentación oficial de TFT](https://developer.riotgames.com/docs/tft), [cliente de protocolo del autor](https://github.com/Mathss18/lol-headless-client/blob/master/src/suppliers/session.supplier.ts) y [AbstractLedgeEndpoint](https://github.com/DrMaxis/custom-league-client/blob/main/Core/src/main/java/com/hawolt/client/resources/ledge/AbstractLedgeEndpoint.java). La solución actual se contrastó con la sesión y el comportamiento reales; no depende de trasladar a ciegas contratos antiguos de LoL.

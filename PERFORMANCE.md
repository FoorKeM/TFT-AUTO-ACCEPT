# Consumo, pausa y cierre

El trabajador permanece en espera cuando está desactivado. Con TFT abierto lee únicamente los bytes nuevos de su registro; las peticiones de identidad y autenticación se concentran en conectar y confirmar una aceptación.

Durante la partida cierra HTTP y espera notificaciones nativas de archivos o el cierre del proceso. No consulta la API mientras esa pausa está activa. La ventana y la bandeja no sondean: el trabajador les avisa solo cuando cambia el estado.

Medición en enero de 2027, en el mismo equipo:

| | Python 1.0.18 | C# |
| --- | --- | --- |
| EXE | 12,6 MB | 0,1 MB |
| Procesos | 2 | 1 |
| Apertura | 1,1 s | 0,5 a 0,7 s |
| Memoria en uso / privada | 59 / 24,5 MB | 37 / 24 MB |
| CPU en cola o en partida | menos del 1 % de un núcleo | sin consumo medible en 8 s |

Las cifras de Python son de diciembre de 2026 con TFT abierto; las de C# usan el EXE final con un cliente simulado. Dependen del equipo y del estado de Windows. No se promete consumo nulo.

## Validación

Las pruebas comprueban ausencia de consultas durante la pausa, reanudación en la misma activación, cancelación, cierre de handles y terminación del proceso. Las esperas se prueban también con procesos auxiliares propios.

En dos prácticas reales de TFT, la pausa empezó al entrar en la partida y terminó 0,2 segundos después del final de la primera.

Los informes se generan localmente y no se incorporan al repositorio ni al release. Solo contienen estados y contadores; no se transmiten.

## Reproducir

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

Los diagnósticos usan un escritorio aislado y no se ejecutan durante el uso normal.

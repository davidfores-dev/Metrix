# HardwareHud

HUD de hardware (CPU, GPU, RAM, VRAM, FPS/frametime/1% low) con un overlay colocable y
seleccionable en las cuatro esquinas (por defecto, arriba a la izquierda).

## Por qué es seguro para anticheats

El requisito de partida era no repetir lo que pasó con MSI Afterburner / RivaTuner en
Gears of War: esas herramientas instalan un **driver de kernel propio** (`RTCore64.sys`),
que varios anticheats (EAC, BattlEye) bloquean por estar en listas de *drivers vulnerables*
(vector de ataque BYOVD), incluso sin estar en ejecución.

HardwareHud no instala ningún driver y no toca el proceso del juego en ningún momento:

| Dato | Mecanismo | Nivel |
|---|---|---|
| CPU % | `PerformanceCounter` ("Processor") — lo mismo que usa el Administrador de tareas | Usuario |
| RAM | `GlobalMemoryStatusEx` (WinAPI pública) | Usuario |
| GPU % / VRAM | Contadores "GPU Engine" / "GPU Adapter Memory" de Windows — mismos que el Administrador de tareas | Usuario, multi-fabricante |
| GPU temp / fan | AMD ADL2 (`atiadlxx.dll`) / NVIDIA NVAPI (`nvapi64.dll`) / Intel — DLL del propio driver de GPU | Usuario, sin driver propio |
| FPS / frametime / 1% low | ETW, evento `Present_Start` del proveedor `Microsoft-Windows-DXGI` (igual que PresentMon/CapFrameX) | Lectura pasiva de un trace del SO |
| Overlay | Ventana WPF propia, transparente, click-through, fuera del proceso del juego | Sin hook de DirectX/Vulkan |

Nada de esto hookea `Present()`, inyecta una DLL en el juego, ni instala un `.sys`. Por eso
no debería acabar en ninguna lista negra de anticheat: no hay nada que un escáner de
integridad de memoria o de drivers pueda encontrar sospechoso.

**Limitación conocida y aceptada:** en pantalla completa exclusiva (no borderless) el
overlay no se superpone, porque ninguna ventana externa puede hacerlo sin hookear la
presentación — y hookear es justo lo que se quiso evitar. La inmensa mayoría de juegos
modernos usan borderless/windowed por defecto o lo permiten.

**FPS/frametime requiere ejecutar como administrador** porque iniciar una sesión ETW en
tiempo real exige `SeSystemProfilePrivilege` — es un requisito del propio Windows, no
tiene relación con el anticheat (PresentMon/RTSS tienen la misma exigencia). Sin
elevación, esa fila del HUD simplemente lo indica y el resto de datos funciona igual.

## Soporte multi-fabricante

- **CPU/RAM/GPU %/VRAM**: igual en AMD, NVIDIA e Intel (son contadores de Windows, no de
  fabricante).
- **GPU temp/fan**: proveedor detectado automáticamente por fabricante
  (`Services/Gpu/GpuSensorProviderFactory.cs`):
  - **AMD**: implementado y **verificado en hardware real** (RX 6700 XT, RDNA2) vía
    `ADL2_New_QueryPMLogData_Get`. Los índices de sensor (`SensorIndexEdgeTemp = 8`,
    `SensorIndexFanRpm = 21`) se determinaron empíricamente, no vienen de una cabecera
    pública estable — AMD no documenta un mapeo fijo de índices por generación de GPU.
    Hay un rango de cordura (0–120 °C, <8000 RPM) para que, si el índice no aplica en otra
    familia de GPU AMD, el HUD muestre "N/D" en vez de un dato falso.
  - **NVIDIA**: implementado contra la API pública y estable de NVAPI, pero **sin
    verificar** — esta máquina no tiene GPU NVIDIA. Antes de confiar en él, probarlo en
    hardware NVIDIA real.
  - **Intel**: placeholder ("N/D"). El camino real (Graphics Control Library / Level-Zero
    Sysman) está mucho menos estandarizado entre versiones de driver; no se ha implementado
    a ciegas.

## Estructura

```
HardwareHud.App/
  OverlayWindow.xaml(.cs)      Ventana del HUD: transparente, click-through, esquinas
  App.xaml.cs                   Icono de bandeja (bloquear/desbloquear, elegir esquina, salir)
  Native/                       P/Invoke de bajo nivel (click-through, ventana en primer plano)
  Services/
    CpuMetricsService.cs
    MemoryMetricsService.cs
    GpuMetricsService.cs
    FrameMetricsService.cs      FPS/frametime/1% low vía ETW
    Gpu/                        Un proveedor de temp/fan por fabricante
  ViewModels/HudViewModel.cs
  Settings/HudSettings.cs       Esquina y estado persistidos en %AppData%\HardwareHud
```

## Uso

```powershell
dotnet run --project HardwareHud.App
```

Para FPS/frametime, ejecutar como administrador. El icono de la bandeja del sistema
permite bloquear/desbloquear el overlay (desbloqueado, se puede arrastrar y suelta en la
esquina más cercana) y elegir la esquina directamente.

## Pendiente / siguientes pasos

- Verificar el proveedor NVIDIA en una GPU NVIDIA real antes de darlo por bueno.
- CPU temp y velocidad de ventiladores de caja (no GPU): requieren acceso a los sensores
  de la placa base (Super I/O / EC), que en Windows solo es accesible vía un driver de
  bajo nivel (el mismo problema de fondo que RTCore64 / WinRing0). No se ha añadido a
  propósito, para no reintroducir el riesgo que motivó este proyecto. Si se quiere en el
  futuro, la alternativa más segura es leer la memoria compartida que expone HWiNFO64 (el
  propio HWiNFO64 asume ese riesgo con su driver, y HardwareHud solo leería sus datos ya
  publicados), en vez de instalar un driver propio.
- Implementar Intel GPU temp/fan cuando haya hardware Intel Arc disponible para probarlo.

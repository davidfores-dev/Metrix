# Metrix

HUD de hardware para Windows: FPS/frametime/1% low, uso de GPU y CPU, temperaturas,
reloj por núcleo físico, RAM, VRAM y ventilador. Overlay transparente, click-through,
colocable en las cuatro esquinas o en modo barra compacta arriba del todo. Pensado para
jugar con la información encima sin arriesgarse a un ban de anticheat.

## Qué muestra

| Dato | Detalle |
|---|---|
| FPS / frametime / 1% low | En tiempo real, con mini-gráfica de frametime |
| Uso de GPU | % de uso del adaptador activo, con su nombre si hay más de una GPU |
| Uso de CPU | % global |
| Temperatura de GPU y ventilador | Del driver del fabricante |
| Temperatura de CPU | Sin depender de ninguna otra app abierta (ver abajo) |
| Reloj de CPU | Uno por **núcleo físico** (no por hilo), en tiempo real, igual que HWiNFO |
| RAM / VRAM | Usado / total |

Colores por severidad en todos los datos (verde/ámbar/rojo según uso o temperatura, azul
para el resto) sobre una caja de fondo opaca, para que se lea igual encima de cualquier
juego. Mostrar/ocultar con **Ctrl+Alt+H** o desde el icono de la bandeja de Windows.

## Por qué es seguro para anticheats

El requisito de partida era no repetir lo que le pasó a MSI Afterburner / RivaTuner con
Gears of War: esas herramientas cargan un **driver de kernel propio** (`RTCore64.sys`),
que varios anticheats (EAC, BattlEye) bloquean por estar en listas de *drivers
vulnerables* (vector de ataque BYOVD), incluso sin estar en ejecución.

Metrix no instala ningún driver, no inyecta nada en el proceso del juego y no hookea
DirectX/Vulkan:

| Dato | Mecanismo | Nivel |
|---|---|---|
| CPU % / reloj por núcleo | WMI (`Win32_PerfFormattedData_Counters_ProcessorInformation`) — mismo dato que el Administrador de tareas, fuera de proceso (`wmiprvse.exe`) | Usuario |
| Núcleos físicos | `GetLogicalProcessorInformationEx` (WinAPI pública), para distinguir núcleo de hilo (SMT) | Usuario |
| Temperatura de CPU | WMI de la propia placa Gigabyte (`root\WMI`, `GSA1_ACPIMethod.ZFCGetCurrentTemp`) — la misma consulta que usa Gigabyte Control Center | Usuario, sin driver propio |
| RAM | `GlobalMemoryStatusEx` (WinAPI pública) | Usuario |
| GPU % / VRAM | Contadores "GPU Engine" / "GPU Adapter Memory" de Windows, agrupados por adaptador físico | Usuario, multi-fabricante |
| GPU temp / fan | AMD ADL2 (`atiadlxx.dll`) / NVIDIA NVAPI (`nvapi64.dll`) / Intel — DLL del propio driver de GPU | Usuario, sin driver propio |
| FPS / frametime / 1% low | ETW, evento `Present_Start` del proveedor `Microsoft-Windows-DXGI` (igual que PresentMon/CapFrameX) | Lectura pasiva de un trace del SO |
| Overlay | Ventana WPF propia, transparente, click-through, fuera del proceso del juego | Sin hook de DirectX/Vulkan |

Nada de esto hookea `Present()`, inyecta una DLL en el juego ni carga un `.sys`. Por eso no
debería acabar en ninguna lista negra de anticheat: no hay nada que un escáner de
integridad de memoria o de drivers pueda encontrar sospechoso. Se descartó explícitamente
construir un driver propio para leer la temperatura de CPU (incluso con un interruptor de
activar/desactivar) porque un anticheat a nivel de kernel detecta la presencia/carga del
driver sin importar el estado de ese interruptor.

**Limitación conocida y aceptada:** en pantalla completa exclusiva (no borderless) el
overlay no se superpone, porque ninguna ventana externa puede hacerlo sin hookear la
presentación — y hookear es justo lo que se quiso evitar. La inmensa mayoría de juegos
modernos usan borderless/windowed por defecto o lo permiten.

**FPS/frametime requiere ejecutar como administrador** porque iniciar una sesión ETW en
tiempo real exige `SeSystemProfilePrivilege` — es un requisito del propio Windows, no
tiene relación con el anticheat (PresentMon/RTSS tienen la misma exigencia). Sin
elevación, esa fila del HUD simplemente lo indica y el resto de datos funciona igual.

## Temperatura de CPU

La fuente principal es una consulta WMI a la propia BIOS de las placas Gigabyte
(`GSA1_ACPIMethod.ZFCGetCurrentTemp`, entrada 2), la misma que usa Gigabyte Control
Center — verificada con hardware real (Ryzen 3700X en una X570 I AORUS PRO WIFI). No
depende de ninguna otra app abierta.

Si esa consulta no está disponible (otra placa, otro fabricante), y la opción "temperatura
real via PawnIO" está activada en Settings, se usa PawnIO (github.com/namazso/PawnIO), un
controlador firmado y de código abierto que solo permite lecturas puntuales de los
registros térmicos del procesador — se instala aparte, de forma explícita y visible (el
usuario ve el instalador oficial y lo completa él mismo), nunca en silencio ni empaquetado
dentro de Metrix. Si ninguna de las dos fuentes está disponible, se muestra "N/D" en vez
de un dato inventado.

## Soporte multi-fabricante / multi-GPU

- **CPU/RAM/GPU %/VRAM**: igual en AMD, NVIDIA e Intel (son contadores de Windows, no de
  fabricante).
- **Múltiples GPUs (p. ej. GPU interna + eGPU)**: se agrupan los contadores por adaptador
  físico y se muestra solo el que está realmente trabajando (mayor uso 3D), con su nombre
  junto al dato si hay más de un adaptador presente.
- **GPU temp/fan**: proveedor detectado automáticamente por fabricante
  (`Services/Gpu/GpuSensorProviderFactory.cs`):
  - **AMD**: implementado y **verificado en hardware real** (RX 6700 XT, RDNA2) vía
    `ADL2_New_QueryPMLogData_Get`. Los índices de sensor se determinaron empíricamente,
    con un rango de cordura (0-120 °C, <8000 RPM) para mostrar "N/D" en vez de un dato
    falso si no aplican en otra familia de GPU AMD.
  - **NVIDIA**: temperatura **verificada en hardware real** (RTX 4070 Ti) vía NVAPI
    (`NvAPI_GPU_GetThermalSettings`). El ventilador se muestra como "N/D": NVIDIA no expone
    RPM/velocidad de ventilador en ninguna API pública de NVAPI en GPUs modernas — las
    funciones legacy (`GetTachReading`, `GetCoolerSettings`) devuelven NOT_SUPPORTED, y la
    única alternativa (`ClientFanCoolers*`) es una API sin documentar y sin soporte oficial
    en el SDK de NVIDIA, por lo que implementarla a base de suposiciones mostraría un dato
    inventado — justo lo que este proyecto evita.
  - **Intel**: placeholder ("N/D") hasta tener hardware para probarlo.

## Estructura

```
Metrix.App/
  OverlayWindow.xaml(.cs)       Ventana del HUD: transparente, click-through, esquinas/compacto
  SettingsWindow.xaml(.cs)      Ventana de ajustes: qué mostrar, mostrar/ocultar, alternativas
  App.xaml.cs                   Icono de bandeja, menú, atajo global Ctrl+Alt+H
  Native/                       P/Invoke de bajo nivel (click-through, hotkey, ventana en primer plano)
  Services/
    CpuMetricsService.cs         % de CPU, reloj por núcleo físico
    MemoryMetricsService.cs      RAM
    GpuMetricsService.cs         % y VRAM del adaptador activo, multi-GPU
    FrameMetricsService.cs       FPS/frametime/1% low vía ETW
    GigabyteBiosTempService.cs   Temperatura de CPU vía WMI de la BIOS Gigabyte
    LibreHardwareMonitorCpuTempService.cs  Temperatura real de CPU vía PawnIO (opt-in)
    PawnIoInstaller.cs           Descarga e inicia el instalador oficial firmado de PawnIO
    Gpu/                          Un proveedor de temp/fan por fabricante de GPU
  ViewModels/HudViewModel.cs      Texto y color de cada dato, por severidad
  Settings/HudSettings.cs         Todo lo configurable, persistido en %AppData%\Metrix
```

## Uso

```powershell
dotnet run --project Metrix.App
```

Para FPS/frametime, ejecutar como administrador. Desde el icono de la bandeja del sistema:
bloquear/desbloquear el overlay (desbloqueado, se puede arrastrar y suelta en la esquina
más cercana), elegir esquina o modo compacto, y abrir Settings. **Ctrl+Alt+H** muestra/
oculta el HUD en cualquier momento, incluso con el juego en primer plano.

## Pendiente / siguientes pasos

- Verificar la detección de adaptador activo con una eGPU AMD realmente conectada junto a
  la GPU interna (hecho a priori, sin un segundo adaptador físico para probarlo todavía).
- Portar la temperatura de CPU a un portátil con placa no-Gigabyte (ASUS ROG, Intel
  7700HQ): requiere enumerar por WMI en esa máquina concreta, no se puede adivinar.
- Implementar Intel GPU temp/fan cuando haya hardware Intel Arc disponible para probarlo.

Metrix v1.0.0
HUD de hardware para Windows: overlay transparente y click-through con FPS/frametime/1%
low, uso de GPU y CPU, temperaturas, reloj por núcleo físico, RAM, VRAM y ventilador.
Diseñado desde cero para ser seguro con anticheats: ningún driver de kernel, ningún hook
de proceso, nada que se parezca a lo que hizo que MSI Afterburner/RTSS saltara como falso
positivo en juegos con anticheat (EAC/BattlEye).

Qué hace
FPS / frametime / 1% low con mini-gráfica, leído de forma pasiva de un trace ETW
del propio Windows (Microsoft-Windows-DXGI, evento Present_Start) — la misma técnica
que usan PresentMon/CapFrameX.
Uso de GPU, con detección del adaptador activo cuando hay más de una GPU (por
ejemplo GPU interna + eGPU): se agrupan los contadores por adaptador físico y se muestra
solo el que de verdad está trabajando, con su nombre.
Uso de CPU y reloj por núcleo físico (no por hilo — 8 núcleos en un Ryzen con
SMT, no 16), en tiempo real, vía WMI, igual que usa el Administrador de tareas/HWiNFO.
Temperatura de CPU sin depender de HWiNFO: consulta directa a la BIOS de placas
Gigabyte por WMI (GSA1_ACPIMethod.ZFCGetCurrentTemp), la misma que usa Gigabyte
Control Center, verificada en hardware real. HWiNFO64 queda como alternativa
configurable en Settings para placas donde esa consulta no exista.
Temperatura y ventilador de GPU vía la DLL del propio fabricante (ADL2 en AMD,
verificado en RX 6700 XT; NVAPI en NVIDIA, implementado pero aún sin hardware para
probarlo).
RAM y VRAM, con colores por severidad en todo el HUD (verde/ámbar/rojo según uso o
temperatura) sobre una caja de fondo opaca, pensada para leerse encima de cualquier
juego.
Mostrar/ocultar el HUD con Ctrl+Alt+H desde cualquier sitio, o desde el icono de
la bandeja de Windows. Modo esquina o modo barra compacta arriba del todo.
Cómo lo hace (y por qué es seguro)
Todo el acceso a hardware pasa por mecanismos en espacio de usuario, documentados y sin
tocar el proceso del juego:

WMI (System.Management) para CPU %, reloj por núcleo, RAM, GPU %/VRAM y
temperatura de CPU — se ejecuta fuera de proceso (wmiprvse.exe).
GetLogicalProcessorInformationEx (WinAPI pública) para distinguir núcleos físicos
de hilos lógicos.
ETW (sesión de traza del propio Windows) para FPS/frametime — lectura pasiva, sin
inyectar nada en el juego.
DLLs del propio driver de GPU (ADL2/NVAPI) para temperatura/ventilador de GPU — el
mismo mecanismo que usan las apps oficiales de cada fabricante.
Ventana WPF propia, transparente y click-through, para el overlay — no hookea
DirectX/Vulkan ni el Present() del juego.
Se descartó explícitamente construir un driver de kernel propio para la temperatura de
CPU — incluso con un interruptor de activar/desactivar propuesto durante el desarrollo —
porque un anticheat a nivel de kernel detecta la presencia/carga del driver
independientemente del estado de ese interruptor.

# Win10Drive

Cliente de OneDrive para Windows 10 Mobile (UWP, ARM). Permite explorar, ver, subir, descargar,
compartir, renombrar, mover y eliminar archivos de tu OneDrive, y sincronizar carpetas del teléfono
o de la tarjeta SD hacia OneDrive (solo sube; nunca borra nada).

## Requisitos

- Visual Studio 2017 con la carga de trabajo de desarrollo para UWP.
- Windows 10 Mobile (Lumia u otro dispositivo ARM), versión mínima 10.0.14393.

## Compilar

1. Crea una aplicación en el portal de Azure (registro de aplicaciones) con cuentas personales de Microsoft.
   La dirección de redirección debe ser `https://login.microsoftonline.com/common/oauth2/nativeclient`.
2. En la carpeta `Win10Drive/Win10Drive/` copia `Secrets.example.txt` como `Secrets.cs`
   y reemplaza `TU-CLIENT-ID-AQUI` por tu ID de aplicación.
3. Abre `Win10Drive.sln`, elige ARM y Release, y compila.

`Secrets.cs` no se sube al repositorio y no debe compartirse.

## Notas

- La firma del paquete para la tienda se genera en Visual Studio (Proyecto → Tienda → Crear paquetes).

## Licencia

Win10Drive es software libre: puedes redistribuirlo y/o modificarlo bajo los términos de la
Licencia Pública General de GNU, versión 3, publicada por la Free Software Foundation.

Copyright © 2026 ArtVild.

Este programa se distribuye con la esperanza de que sea útil, pero SIN NINGUNA GARANTÍA. Consulta
el archivo [LICENSE](LICENSE) para más detalles.

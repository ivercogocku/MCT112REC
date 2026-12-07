# MCT112REC v1.0.0

Utilidad Windows x64 para reconstrucción de archivos Mastercard T112 BLK a EBC.

## Alcance
- Procesamiento por lote de todos los BLK en INPUT o de un solo archivo mediante `--file nombre.BLK`.
- BLK físico de 1.014 bytes: 1.012 útiles y filler físico `40 40`.
- Registros BLK consecutivos: descriptor binario de 4 bytes big-endian y cuerpo de longitud indicada; sin alineamiento entre registros.
- EBC: cabecera de 128 bytes, descriptor `40` + longitud de 3 bytes big-endian, cuerpo sin conversión y padding `00` hasta el siguiente límite de 4 bytes.
- Verificación byte a byte de los cuerpos y su orden antes de publicar.
- Un EBC y un BLK procesado con nombres únicos por archivo; originales no se modifican.
- Un XLSX consolidado con seis hojas y un LOG por lote.

## Compilación Windows
El workflow `.github/workflows/build-windows.yml` compila con .NET 8 en un runner Windows y publica un artefacto ZIP.
Para ejecutarlo manualmente: GitHub → Actions → Build MCT112REC Windows → Run workflow → Run workflow.
El artefacto aparece al finalizar el trabajo en la sección Artifacts de esa ejecución.

## Instalación
Extraer el paquete de despliegue. Editar `CONFIG/MCT112REC.CFG` y verificar las seis rutas. Colocar archivos BLK en INPUT.

## Ejecución
- Lote completo: `BATCH/EJECUTAR_MCT112REC.BAT`
- Un archivo: `BATCH/EJECUTAR_MCT112REC.BAT --file IPM112A.BLK`
- Configuración alternativa: `BATCH/EJECUTAR_MCT112REC.BAT --config D:\ruta\MCT112REC.CFG`

## Estados
Los archivos VALIDADO se mueven a PROCESADOS. Los OBSERVADOS/RECHAZADOS permanecen en INPUT. Si se publica EBC pero falla el movimiento del BLK, el archivo queda OBSERVADO y el LOG deja constancia.

## Regresión técnica conocida
Las muestras A/B/C fueron analizadas fuera del ejecutable. Sus cuerpos BLK se comparan registro por registro con:
- A: IPM112A.ebc (562 registros; 371.016 bytes)
- B: IPM112B.ebc (374 registros; 225.864 bytes)
- C: IPM112C_RECONSTRUIDO.EBC (1.603 registros; 1.142.440 bytes)
Las cabeceras tienen campos temporales dinámicos, por lo que las comparaciones integrales deben separar la cabecera de los registros.

## Estado
Esta compilación debe validarse en TEST con los archivos de referencia y el procedimiento operativo del equipo. No usar en producción sin aprobación.

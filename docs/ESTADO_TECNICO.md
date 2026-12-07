# Estado técnico de MCT112REC v1.0.0

## Alcance acordado
Automatizar la reconstrucción ya analizada de BLK Mastercard T112 hacia EBC, manteniendo intacto el contenido y el orden de los registros. Un lote genera EBC, informe Excel consolidado y LOG detallado. Los BLK originales se mueven a PROCESADOS únicamente tras validar y publicar el EBC. OBSERVADOS/RECHAZADOS permanecen en INPUT.

## Archivos de referencia disponibles
- IPM112A.blk / IPM112A.ebc
- IPM112B.blk / IPM112B.ebc
- IPM112C.blk / IPM112C_RECONSTRUIDO.EBC
- IPM112C.ebc es la salida parcial de IP840010 y no es referencia completa para C.

## Hallazgos binarios previos
Las conversaciones previas documentan:
- BLK físico: 1.014 bytes; zona útil: 1.012 bytes; filler físico 40 40.
- Cabecera EBC: 128 bytes.
- Los registros EBC tienen descriptor de 4 bytes, longitud de 3 bytes y alineamiento a 4 bytes.
- Los archivos A y B se compararon con sus EBC originales. C se comparó con la reconstrucción completa previamente validada en TEST.
- No debe suponerse que 5956/F5F9F5F6 dentro de datos sea un descriptor.

## No confundir con una versión ejecutable validada
El código que actualmente se encuentra en src/MCT112REC/Program.cs es un esqueleto de trabajo y NO implementa aún todos los controles ni el formato final acordado. En particular:
- Su parser BLK de 4 bytes big-endian para longitud no ha sido validado contra los archivos y no debe usarse como conversión final.
- La cabecera se copia desde una plantilla EBC; no se genera todavía automáticamente desde sus campos dinámicos.
- El reporte está como JSON, no como XLSX de seis hojas.
- No se ha ejecutado comparación automatizada del EXE con A/B/C.
- No ejecutar este código con BLK reales ni habilitarlo en producción.

## Criterios para liberar
1. Implementar la lectura del formato BLK contrastada con A/B/C y respetar el descriptor real documentado.
2. Generar cabecera de 128 bytes a partir de la estructura y los campos temporales identificados y probados.
3. Generar descriptor EBC y padding con bytes exactos confirmados, sin inferir valores.
4. Pruebas unitarias y de regresión automatizadas A/B/C, comparación binaria completa donde corresponda, y verificación separada de los campos dinámicos de cabecera si así se acuerda.
5. XLSX consolidado con hojas Resumen Ejecutivo, Archivos Procesados, Tipos de Registros, Validaciones, Integridad y Trazabilidad.
6. LOG detallado por lote, manejo de reintentos y consistencia de movimientos.
7. Compilar win-x64 con .NET 8 y publicar artefacto. Sólo entonces efectuar pruebas operativas de TEST.

## Seguridad operativa
El repositorio no debe contener datos productivos de tarjetahabientes ni archivos reales BLK/EBC. Usar fixtures anonimizados o hashes y pruebas internas controladas.

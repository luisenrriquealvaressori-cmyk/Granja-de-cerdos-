-- ============================================================================
-- AGROPIG INTELLIGENCE SUITE - CARGA DE INVENTARIO DE FÁRMACOS VETERINARIOS 08
-- Inserta los 14 fármacos en insumos_catalogo (categoría 'MED') y registra su
-- apertura inicial en movimientos_kardex (el trigger trg_actualizar_stock_kardex
-- actualiza stock_actual sin duplicar cantidades). Script idempotente.
-- ============================================================================

BEGIN;

WITH params AS (
    SELECT
        COALESCE(
            (SELECT id FROM granjas WHERE id = 'a0000000-0000-0000-0000-000000000001' LIMIT 1),
            (SELECT id FROM granjas ORDER BY created_at LIMIT 1)
        ) AS granja_id,
        (SELECT id FROM categorias_insumos WHERE codigo = 'MED' LIMIT 1) AS categoria_id,
        COALESCE(
            (SELECT id FROM usuarios_operadores WHERE lower(nombre_usuario) = 'admin' LIMIT 1),
            (SELECT id FROM usuarios_operadores WHERE rol = 'administrador_financiero' AND activo = TRUE ORDER BY created_at LIMIT 1)
        ) AS admin_id
),
seed_farmacos (codigo_sku, nombre, unidad_medida, stock_inicial, stock_minimo, descripcion) AS (
    VALUES
        ('MED-CATOSAL-100',    'Catosal (100 ml)',                     'ml', 100.00::numeric(12,2),  20.00::numeric(12,2), 'Presentación: 1 frasco x 100 ml. Estimulante metabólico (butafosfán + vitamina B12).'),
        ('MED-ENGORDAN-100',   'Engordan Plus ADE (100 ml)',           'ml', 100.00::numeric(12,2),  20.00::numeric(12,2), 'Presentación: 1 frasco x 100 ml. Multivitamínico inyectable ADE y promotor de ganancia de peso.'),
        ('MED-UNIVIT-100',     'Univit AD³E (100 ml)',                 'ml', 100.00::numeric(12,2),  20.00::numeric(12,2), 'Presentación: 1 frasco x 100 ml. Complejo vitamínico A, D3 y E para soporte reproductivo e inmunidad.'),
        ('MED-REVITAFOS-50',   'Revitafos Plus B-12 (50 ml)',          'ml',  50.00::numeric(12,2),  10.00::numeric(12,2), 'Presentación: 1 frasco x 50 ml. Reconstituyente fosforado con vitamina B12.'),
        ('MED-FENACUR-1000',   'Fenacur (1 L / 1000 ml)',              'ml', 1000.00::numeric(12,2), 200.00::numeric(12,2), 'Presentación: 1 envase x 1 L (1,000 ml). Antiparasitario interno de amplio espectro.'),
        ('MED-DEXALAB-20',     'Dexalab (20 ml)',                      'ml',  20.00::numeric(12,2),   5.00::numeric(12,2), 'Presentación: 1 frasco x 20 ml. Antiinflamatorio esteroidal inyectable (dexametasona).'),
        ('MED-TRIMELER-100',   'Trimeler (100 ml)',                    'ml', 100.00::numeric(12,2),  20.00::numeric(12,2), 'Presentación: 1 frasco x 100 ml. Antibiótico bactericida de amplio espectro.'),
        ('MED-VITK-10',        'Vitamina K (10 ml x 2 frascos)',       'ml',  20.00::numeric(12,2),   5.00::numeric(12,2), 'Presentación: 2 frascos x 10 ml (20 ml totales). Antihemorrágico y coadyuvante de coagulación.'),
        ('MED-TCD-20',         'TCD (20 ml)',                          'ml',  20.00::numeric(12,2),   5.00::numeric(12,2), 'Presentación: 1 frasco x 20 ml. Fármaco inyectable de uso veterinario.'),
        ('MED-VETALAB-50',     'Vetalab Compuesto (50 ml)',            'ml',  50.00::numeric(12,2),  10.00::numeric(12,2), 'Presentación: 1 frasco x 50 ml. Analgésico, antipirético y antiespasmódico veterinario.'),
        ('MED-IVERMEC-50',     'Ivermectina 1% (50 ml)',               'ml',  50.00::numeric(12,2),  10.00::numeric(12,2), 'Presentación: 1 frasco x 50 ml. Endectocida (antiparasitario interno y externo) al 1%.'),
        ('MED-PROTEIZOO-20',   'Proteizoo Plus (20 ml)',               'ml',  20.00::numeric(12,2),   5.00::numeric(12,2), 'Presentación: 1 frasco x 20 ml. Reconstituyente inyectable de aminoácidos y vitaminas.'),
        ('MED-DEXAMET-LH-50',  'Dexametazona LH (50 ml)',              'ml',  50.00::numeric(12,2),  10.00::numeric(12,2), 'Presentación: 1 frasco x 50 ml. Corticosteroide antiinflamatorio y antialérgico.'),
        ('MED-HIERRO-B12-100', 'Hierro + Complejo B + B12 (100 ml)',   'ml', 100.00::numeric(12,2),  20.00::numeric(12,2), 'Presentación base: 1 frasco x 100 ml (ajustable en Editar Insumo si el frasco es de otro volumen). Antianémico inyectable con complejo B y B12.')
),
inserted_insumos AS (
    INSERT INTO insumos_catalogo (
        id, granja_id, categoria_id, codigo_sku, nombre, unidad_medida,
        stock_actual, stock_minimo_seguridad, costo_unitario_promedio_usd,
        silo_deposito_id, estado_stock, descripcion, activo
    )
    SELECT
        gen_random_uuid(),
        p.granja_id,
        p.categoria_id,
        s.codigo_sku,
        s.nombre,
        s.unidad_medida,
        0.00,
        s.stock_minimo,
        0.0000,
        NULL,
        'optimo',
        s.descripcion,
        TRUE
    FROM seed_farmacos s
    CROSS JOIN params p
    WHERE p.granja_id IS NOT NULL
      AND p.categoria_id IS NOT NULL
    ON CONFLICT (codigo_sku) DO NOTHING
    RETURNING id, granja_id, codigo_sku
)
INSERT INTO movimientos_kardex (
    granja_id, insumo_id, silo_id, tipo_movimiento, fecha_hora,
    cantidad, costo_unitario_usd, saldo_stock_resultante,
    documento_referencia, proveedor, responsable_id, observaciones
)
SELECT
    i.granja_id,
    i.id,
    NULL,
    'entrada_compra',
    NOW(),
    s.stock_inicial,
    0.0000,
    s.stock_inicial,
    'Apertura de Inventario Inicial - Farmacia',
    'Inventario Inicial Farmacia',
    p.admin_id,
    s.descripcion
FROM inserted_insumos i
JOIN seed_farmacos s ON s.codigo_sku = i.codigo_sku
CROSS JOIN params p
WHERE s.stock_inicial > 0;

COMMIT;

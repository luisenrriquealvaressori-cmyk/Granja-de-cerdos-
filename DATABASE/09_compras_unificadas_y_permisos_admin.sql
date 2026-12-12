-- ============================================================================
-- AGROPIG INTELLIGENCE SUITE - COMPRAS UNIFICADAS & EDICIÓN DE LABORES 09
-- Unifica órdenes de compra para Cerdos, Alimento y Productos/Fármacos,
-- enlaza ordenes_compra con gastos_operativos_transacciones y habilita
-- client_sync_id para edición controlada desde la App Móvil por Administrador.
-- ============================================================================

BEGIN;

ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS tipo_compra VARCHAR(30) NOT NULL DEFAULT 'producto';
ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS numero_factura VARCHAR(80);
ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS gasto_transaccion_id UUID REFERENCES gastos_operativos_transacciones(id) ON DELETE SET NULL;

ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS client_sync_id VARCHAR(100);

CREATE INDEX IF NOT EXISTS idx_ordenes_compra_tipo_fecha
    ON ordenes_compra (tipo_compra, fecha_emision DESC);

CREATE INDEX IF NOT EXISTS idx_gastos_client_sync_id
    ON gastos_operativos_transacciones (client_sync_id)
    WHERE client_sync_id IS NOT NULL;

COMMIT;

-- FlatLedger Architecture B: durable receipt grouping and whole-receipt reversal.
-- Additive migration. Review and execute through the normal deployment process;
-- this file is not executed by the application.

BEGIN;

ALTER TABLE public.maintenance_payments
    ADD COLUMN IF NOT EXISTS receipt_id uuid;

ALTER TABLE public.maintenance_payments
    ADD COLUMN IF NOT EXISTS reversed_at timestamptz,
    ADD COLUMN IF NOT EXISTS reversed_by bigint,
    ADD COLUMN IF NOT EXISTS reversal_reason text;

-- Historical rows have no reliable receipt grouping evidence. Give each row its
-- own receipt identity rather than guessing groups from idempotency keys.
UPDATE public.maintenance_payments
SET receipt_id = gen_random_uuid()
WHERE receipt_id IS NULL;

ALTER TABLE public.maintenance_payments
    ALTER COLUMN receipt_id SET NOT NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'fk_maintenance_reversed_by'
          AND conrelid = 'public.maintenance_payments'::regclass
    ) THEN
        ALTER TABLE public.maintenance_payments
            ADD CONSTRAINT fk_maintenance_reversed_by
                FOREIGN KEY (reversed_by) REFERENCES public.users(id);
    END IF;
END;
$$;

CREATE INDEX IF NOT EXISTS idx_maintenance_receipt
    ON public.maintenance_payments (society_id, receipt_id);

CREATE INDEX IF NOT EXISTS idx_maintenance_active_receipt
    ON public.maintenance_payments (society_id, receipt_id)
    WHERE is_deleted = false;

COMMIT;

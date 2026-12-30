-- Run once in Supabase: SQL Editor > New query > paste > Run. Safe to run again.
--
-- 1. Adds the table the website's contact form needs.
-- 2. Lets the society save income that belongs to no flat, such as bank interest.
-- 3. Turns on row security for every table, so nobody can read or change data with the
--    public Supabase key. FlatLedger's API is not affected when it connects as "postgres",
--    the owner of these tables. The first check below stops the script if you are not that user.

BEGIN;

DO $$
BEGIN
    IF current_user <> 'postgres' THEN
        RAISE EXCEPTION 'Run this as postgres. You are %.', current_user;
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS public.contact_requests (
    id          BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    public_id   UUID         NOT NULL DEFAULT gen_random_uuid(),
    name        VARCHAR(100) NOT NULL,
    email       VARCHAR(255) NOT NULL,
    subject     VARCHAR(200),
    message     TEXT         NOT NULL,
    status      VARCHAR(20)  NOT NULL DEFAULT 'New',
    created_at  TIMESTAMPTZ  NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_contact_requests_public_id ON public.contact_requests (public_id);
CREATE INDEX IF NOT EXISTS idx_contact_requests_created_at ON public.contact_requests (created_at DESC);

-- Income without a flat, and showing it in the cash book and payment list.
ALTER TABLE public.maintenance_payments ALTER COLUMN flat_id DROP NOT NULL;

DO $$
DECLARE def text; f regprocedure;
BEGIN
    FOR f IN SELECT p.oid::regprocedure FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
             WHERE n.nspname = 'public' AND p.proname IN ('get_fund_ledger_report', 'get_maintenance_payment_register')
    LOOP
        def := pg_get_functiondef(f);
        def := regexp_replace(def, '(?<!LEFT )JOIN flats f ON', 'LEFT JOIN flats f ON', 'g');
        IF position('''Society''' IN def) = 0 THEN
            def := replace(def, $q$f.flat_no || ' - ' || COALESCE(f.owner_name, 'Unknown') AS reference$q$,
                                $q$COALESCE(f.flat_no || ' - ' || COALESCE(f.owner_name, 'Unknown'), 'Society') AS reference$q$);
        END IF;
        EXECUTE def;
    END LOOP;
END $$;

DO $$
DECLARE t record;
BEGIN
    FOR t IN SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND NOT rowsecurity LOOP
        EXECUTE format('ALTER TABLE public.%I ENABLE ROW LEVEL SECURITY', t.tablename);
    END LOOP;
END $$;

COMMIT;

-- Should show 0.
SELECT count(*) AS tables_still_open FROM pg_tables WHERE schemaname = 'public' AND NOT rowsecurity;

-- Bills paid above their amount by the old bug. Should show no rows.
-- To correct one: undo that flat's payment in FlatLedger and add it again.
SELECT f.flat_no, b.period, b.amount, SUM(p.amount) AS paid
FROM   public.bills b
JOIN   public.flats f ON f.id = b.flat_id
JOIN   public.maintenance_payments p ON p.bill_id = b.id AND NOT p.is_deleted AND p.reversed_at IS NULL
WHERE  NOT b.is_deleted
GROUP  BY f.flat_no, b.period, b.amount
HAVING SUM(p.amount) > b.amount
ORDER  BY f.flat_no, b.period;

-- Run in Supabase AFTER 20261230_contact_form_and_row_security.sql: SQL Editor > New query > paste > Run.
-- Safe to run again. If anything fails, nothing is changed.
--
-- 1. Closes Supabase's own public API to this data. The website and the mobile app both use
--    FlatLedger's API, so they are not affected.
-- 2. Protects accounts: deleting a flat or a society can no longer delete its bills and payments.
-- 3. One login per email and per username, checked by the database too.
-- 4. Faster login refresh; removes old login tokens and duplicate indexes.
-- 5. Moves tables that FlatLedger does not use to a separate schema called "unused". No data is deleted.

BEGIN;
SET LOCAL lock_timeout = '10s';

DO $$
BEGIN
    IF current_user <> 'postgres' THEN
        RAISE EXCEPTION 'Run this as postgres. You are %.', current_user;
    END IF;
    IF to_regclass('public.contact_requests') IS NULL THEN
        RAISE EXCEPTION 'Run 20261230_contact_form_and_row_security.sql first.';
    END IF;
END $$;

-- 1. Public access ------------------------------------------------------------
REVOKE ALL ON ALL TABLES    IN SCHEMA public FROM anon, authenticated;
REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM anon, authenticated;
ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON TABLES    FROM anon, authenticated;
ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON SEQUENCES FROM anon, authenticated;
ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON FUNCTIONS FROM anon, authenticated;

DO $$
DECLARE f regprocedure;
BEGIN
    -- FlatLedger's own functions only, not ones that belong to an extension.
    FOR f IN SELECT p.oid::regprocedure FROM pg_proc p
             WHERE p.pronamespace = 'public'::regnamespace AND p.prokind = 'f' AND pg_get_userbyid(p.proowner) = current_user
               AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = p.oid AND d.deptype = 'e')
    LOOP
        EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC, anon, authenticated', f);
        EXECUTE format('ALTER FUNCTION %s SET search_path = public', f);
    END LOOP;
END $$;

-- 2. Money records are never deleted along with something else ----------------
DO $$
DECLARE c record;
BEGIN
    FOR c IN SELECT conrelid::regclass AS tbl, conname, pg_get_constraintdef(oid) AS def
             FROM pg_constraint
             WHERE contype = 'f' AND confdeltype = 'c'
               AND conrelid  = ANY (ARRAY['public.flats','public.users','public.bills','public.maintenance_payments',
                                          'public.expenses','public.adjustments','public.payments']::regclass[])
               AND confrelid = ANY (ARRAY['public.societies','public.flats']::regclass[])
    LOOP
        EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I', c.tbl, c.conname);
        EXECUTE format('ALTER TABLE %s ADD CONSTRAINT %I %s', c.tbl, c.conname, replace(c.def, 'ON DELETE CASCADE', 'ON DELETE RESTRICT'));
    END LOOP;
END $$;

-- 3. One login per email and username -----------------------------------------
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM public.users WHERE NOT is_deleted AND email <> '' GROUP BY lower(email) HAVING count(*) > 1)
    OR EXISTS (SELECT 1 FROM public.users WHERE NOT is_deleted AND username <> '' GROUP BY lower(username) HAVING count(*) > 1) THEN
        RAISE EXCEPTION 'Two active users share an email or username. Correct that first, then run this again.';
    END IF;
END $$;
CREATE UNIQUE INDEX IF NOT EXISTS ux_users_active_email    ON public.users (lower(email))    WHERE NOT is_deleted AND email <> '';
CREATE UNIQUE INDEX IF NOT EXISTS ux_users_active_username ON public.users (lower(username)) WHERE NOT is_deleted AND username <> '';

-- 4. Login tokens and indexes -------------------------------------------------
DELETE FROM public.refresh_tokens        WHERE expires_at < now() - interval '30 days';
DELETE FROM public.password_reset_tokens WHERE expires_at < now() - interval '30 days';
CREATE INDEX IF NOT EXISTS idx_refresh_tokens_hash        ON public.refresh_tokens (token_hash);
CREATE INDEX IF NOT EXISTS idx_password_reset_tokens_hash ON public.password_reset_tokens (token_hash);
CREATE INDEX IF NOT EXISTS idx_password_reset_tokens_user ON public.password_reset_tokens (user_id);

-- Each of these repeats another index, which stays.
DROP INDEX IF EXISTS public.idx_societies_public_id;    -- ux_societies_public_id
DROP INDEX IF EXISTS public.ux_plans_name;              -- unique_plan_name
DROP INDEX IF EXISTS public.idx_adjustments_society;    -- idx_adjustments_society_type_period
DROP INDEX IF EXISTS public.idx_bills_flat;             -- idx_bills_flat_period
DROP INDEX IF EXISTS public.idx_bills_society_period;   -- idx_bills_society_period_deleted
DROP INDEX IF EXISTS public.idx_maintenance_flat;       -- idx_mp_flat_date

-- 5. Tables no part of FlatLedger uses ----------------------------------------
-- To bring one back: ALTER TABLE unused.<name> SET SCHEMA public;
CREATE SCHEMA IF NOT EXISTS unused;
DO $$
DECLARE t text;
BEGIN
    FOREACH t IN ARRAY ARRAY['attachments','bill_items','bill_payment_allocations','bill_statuses','feature_flags','jobs',
                             'maintenance_components','maintenance_cycles','maintenance_plans','maintenance_rate_history',
                             'plan_components','plan_price_history','subscription_payments','subscription_snapshots','v_opening_bal']
    LOOP
        IF to_regclass('public.' || t) IS NOT NULL THEN
            EXECUTE format('ALTER TABLE public.%I SET SCHEMA unused', t);
        END IF;
    END LOOP;
END $$;

COMMIT;

-- Result: every number in "should_be_0" must be 0.
SELECT (SELECT count(*) FROM pg_tables WHERE schemaname = 'public' AND NOT rowsecurity)
     + (SELECT count(*) FROM information_schema.role_table_grants WHERE table_schema = 'public' AND grantee IN ('anon', 'authenticated')) AS should_be_0,
       (SELECT count(*) FROM pg_tables WHERE schemaname = 'public') AS tables_in_use,
       (SELECT count(*) FROM pg_tables WHERE schemaname = 'unused') AS tables_set_aside;

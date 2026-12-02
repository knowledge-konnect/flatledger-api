-- Persist the society's explicit confirmation that it has no opening balances.
ALTER TABLE public.societies
    ADD COLUMN IF NOT EXISTS opening_balance_confirmed_none boolean NOT NULL DEFAULT false;

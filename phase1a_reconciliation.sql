-- FlatLedger Phase 1A reconciliation queries.
-- SELECT statements only. Replace NULL filter values when narrowing a run.

-- 1. Bill paid_amount versus direct active maintenance payments.
-- bill_payment_allocations is intentionally excluded here and checked separately
-- below so the same payment is not counted twice.
WITH filter_params AS (
    SELECT NULL::bigint AS society_id, NULL::bigint AS flat_id
), direct AS (
    SELECT b.id AS bill_id,
           b.public_id AS bill_public_id,
           b.society_id,
           b.flat_id,
           b.period,
           b.amount,
           COALESCE(b.paid_amount, 0) AS stored_paid_amount,
           COALESCE(SUM(mp.amount), 0) AS direct_payment_total,
           COUNT(mp.id) AS direct_payment_rows
    FROM public.bills b
    LEFT JOIN public.maintenance_payments mp
      ON mp.bill_id = b.id AND mp.is_deleted = false
    CROSS JOIN filter_params p
    WHERE b.is_deleted = false
      AND (p.society_id IS NULL OR b.society_id = p.society_id)
      AND (p.flat_id IS NULL OR b.flat_id = p.flat_id)
    GROUP BY b.id, b.public_id, b.society_id, b.flat_id,
             b.period, b.amount, b.paid_amount
)
SELECT bill_id, bill_public_id, society_id, flat_id, period, amount,
       stored_paid_amount, direct_payment_total,
       stored_paid_amount - direct_payment_total AS difference,
       direct_payment_rows
FROM direct
WHERE stored_paid_amount <> direct_payment_total
ORDER BY society_id, flat_id, period;

-- 2. Historical bill_payment_allocations, reported separately.
-- Do not add allocation_total to direct_payment_total: both may represent
-- the same historical payment model.
-- Every allocation row is retained, including soft-deleted and orphaned
-- payment or bill references. Missing bill references have NULL bill context
-- because the allocation table has no society_id of its own.
WITH filter_params AS (
    SELECT NULL::bigint AS society_id, NULL::bigint AS flat_id
), classified AS (
    SELECT bpa.id AS allocation_id,
           bpa.bill_id,
           bpa.payment_id,
           bpa.allocated_amount,
           b.public_id AS bill_public_id,
           b.is_deleted AS bill_is_deleted,
           b.society_id,
           b.flat_id,
           b.period,
           CASE
               WHEN mp.id IS NULL THEN 'payment_missing'
               WHEN mp.is_deleted = true THEN 'payment_soft_deleted'
               ELSE 'payment_active'
           END AS payment_record_class
    FROM public.bill_payment_allocations bpa
    LEFT JOIN public.bills b ON b.id = bpa.bill_id
    LEFT JOIN public.maintenance_payments mp ON mp.id = bpa.payment_id
    CROSS JOIN filter_params p
    WHERE (p.society_id IS NULL OR b.society_id = p.society_id)
      AND (p.flat_id IS NULL OR b.flat_id = p.flat_id)
)
SELECT bill_id,
       bill_public_id,
       bill_is_deleted,
       society_id,
       flat_id,
       period,
       COALESCE(SUM(allocated_amount) FILTER (WHERE payment_record_class = 'payment_active'), 0) AS active_payment_allocation_total,
       COUNT(*) FILTER (WHERE payment_record_class = 'payment_active') AS active_payment_allocation_rows,
       COALESCE(SUM(allocated_amount) FILTER (WHERE payment_record_class = 'payment_soft_deleted'), 0) AS soft_deleted_payment_allocation_total,
       COUNT(*) FILTER (WHERE payment_record_class = 'payment_soft_deleted') AS soft_deleted_payment_allocation_rows,
       COALESCE(SUM(allocated_amount) FILTER (WHERE payment_record_class = 'payment_missing'), 0) AS missing_payment_allocation_total,
       COUNT(*) FILTER (WHERE payment_record_class = 'payment_missing') AS missing_payment_allocation_rows,
       ARRAY_AGG(allocation_id ORDER BY allocation_id) AS allocation_ids,
       ARRAY_AGG(payment_id ORDER BY allocation_id) AS payment_ids
FROM classified
GROUP BY bill_id, bill_public_id, bill_is_deleted, society_id, flat_id, period
ORDER BY society_id NULLS LAST, flat_id NULLS LAST, bill_id;

-- 3. Opening dues reconciliation.
-- This proves only arithmetic represented by active adjustment-linked payment
-- rows. Deleted payment history is reported separately for manual review.
WITH filter_params AS (
    SELECT NULL::bigint AS society_id, NULL::bigint AS flat_id
), dues AS (
    SELECT a.id AS adjustment_id,
           a.public_id AS adjustment_public_id,
           a.society_id,
           a.flat_id,
           a.amount AS original_due,
           a.remaining_amount,
           COALESCE(SUM(mp.amount), 0) AS active_linked_payments,
           COUNT(mp.id) AS active_linked_rows
    FROM public.adjustments a
    LEFT JOIN public.maintenance_payments mp
      ON mp.adjustment_id = a.id AND mp.is_deleted = false
    CROSS JOIN filter_params p
    WHERE a.entry_type = 'opening_balance'
      AND a.is_deleted = false
      AND a.amount > 0
      AND (p.society_id IS NULL OR a.society_id = p.society_id)
      AND (p.flat_id IS NULL OR a.flat_id = p.flat_id)
    GROUP BY a.id, a.public_id, a.society_id, a.flat_id,
             a.amount, a.remaining_amount
)
SELECT adjustment_id, adjustment_public_id, society_id, flat_id,
       original_due, remaining_amount, active_linked_payments,
       original_due - active_linked_payments AS expected_remaining,
       remaining_amount - (original_due - active_linked_payments) AS difference,
       active_linked_rows
FROM dues
WHERE remaining_amount <> original_due - active_linked_payments
ORDER BY society_id, flat_id, adjustment_id;

-- 4. Negative opening credits.
-- Do not treat linked maintenance payments as credit consumption. This query
-- reports original credit, remaining credit, and any activity separately.
WITH filter_params AS (
    SELECT NULL::bigint AS society_id, NULL::bigint AS flat_id
)
SELECT a.id AS adjustment_id,
       a.public_id AS adjustment_public_id,
       a.society_id,
       a.flat_id,
       a.amount AS original_credit_signed,
       a.remaining_amount AS remaining_credit_signed,
       ABS(a.amount) AS original_credit_amount,
       ABS(a.remaining_amount) AS remaining_credit_amount,
       COALESCE(SUM(mp.amount), 0) AS linked_payment_activity,
       COUNT(mp.id) AS linked_payment_rows,
       CASE WHEN COUNT(mp.id) = 0
            THEN 'no_linked_activity'
            ELSE 'activity_requires_manual_review'
       END AS review_status
FROM public.adjustments a
LEFT JOIN public.maintenance_payments mp
  ON mp.adjustment_id = a.id AND mp.is_deleted = false
CROSS JOIN filter_params p
WHERE a.entry_type = 'opening_balance'
  AND a.is_deleted = false
  AND (a.amount < 0 OR a.remaining_amount < 0)
  AND (p.society_id IS NULL OR a.society_id = p.society_id)
  AND (p.flat_id IS NULL OR a.flat_id = p.flat_id)
GROUP BY a.id, a.public_id, a.society_id, a.flat_id,
         a.amount, a.remaining_amount
ORDER BY a.society_id, a.flat_id, a.id;

-- 5. Advance candidates and flat advance fields.
-- Unlinked payments are candidates only; they are not automatically classified
-- as advances. Negative opening credits are shown separately.
WITH filter_params AS (
    SELECT NULL::bigint AS society_id, NULL::bigint AS flat_id
), unlinked AS (
    SELECT mp.society_id, mp.flat_id,
           SUM(mp.amount) AS unlinked_payment_total,
           COUNT(*) AS unlinked_payment_rows
    FROM public.maintenance_payments mp
    CROSS JOIN filter_params p
    WHERE mp.is_deleted = false
      AND mp.bill_id IS NULL
      AND mp.adjustment_id IS NULL
      AND (p.society_id IS NULL OR mp.society_id = p.society_id)
      AND (p.flat_id IS NULL OR mp.flat_id = p.flat_id)
    GROUP BY mp.society_id, mp.flat_id
), credits AS (
    SELECT a.society_id, a.flat_id,
           SUM(-a.remaining_amount) AS remaining_opening_credit
    FROM public.adjustments a
    CROSS JOIN filter_params p
    WHERE a.is_deleted = false
      AND a.entry_type = 'opening_balance'
      AND a.remaining_amount < 0
      AND (p.society_id IS NULL OR a.society_id = p.society_id)
      AND (p.flat_id IS NULL OR a.flat_id = p.flat_id)
    GROUP BY a.society_id, a.flat_id
)
SELECT f.society_id,
       f.id AS flat_id,
       f.public_id AS flat_public_id,
       f.flat_no,
       COALESCE(f.advance_balance, 0) AS stored_flat_advance_balance,
       COALESCE(u.unlinked_payment_total, 0) AS unlinked_payment_candidate_total,
       COALESCE(u.unlinked_payment_rows, 0) AS unlinked_payment_candidate_rows,
       COALESCE(c.remaining_opening_credit, 0) AS remaining_opening_credit,
       'manual_classification_required' AS review_status
FROM public.flats f
LEFT JOIN unlinked u ON u.society_id = f.society_id AND u.flat_id = f.id
LEFT JOIN credits c ON c.society_id = f.society_id AND c.flat_id = f.id
CROSS JOIN filter_params p
WHERE f.is_deleted = false
  AND (p.society_id IS NULL OR f.society_id = p.society_id)
  AND (p.flat_id IS NULL OR f.id = p.flat_id)
  AND (
       COALESCE(f.advance_balance, 0) <> 0
    OR COALESCE(u.unlinked_payment_total, 0) <> 0
    OR COALESCE(c.remaining_opening_credit, 0) <> 0
  )
ORDER BY f.society_id, f.flat_no;

-- 6. Bill status validation using actual backend transitions.
-- Zero-value bills are listed as zero_value_bill, not treated as false status
-- mismatches. 'overdue' is retained as a historical/manual-review status because
-- no current payment/billing service transition to overdue was found.
WITH filter_params AS (
    SELECT NULL::bigint AS society_id, NULL::bigint AS flat_id
)
SELECT b.id,
       b.public_id,
       b.society_id,
       b.flat_id,
       b.period,
       b.amount,
       COALESCE(b.paid_amount, 0) AS paid_amount,
       b.balance_amount,
       b.status_code,
       CASE
           WHEN b.amount = 0 THEN 'zero_value_bill'
           WHEN COALESCE(b.paid_amount, 0) < 0 THEN 'negative_paid_amount'
           WHEN COALESCE(b.paid_amount, 0) > b.amount THEN 'overpaid_bill'
           WHEN b.status_code = 'overdue' THEN 'overdue_manual_review'
           WHEN COALESCE(b.paid_amount, 0) = 0
                AND b.status_code <> 'unpaid' THEN 'expected_unpaid'
           WHEN COALESCE(b.paid_amount, 0) > 0
                AND COALESCE(b.paid_amount, 0) < b.amount
                AND b.status_code <> 'partial' THEN 'expected_partial'
           WHEN COALESCE(b.paid_amount, 0) >= b.amount
                AND b.amount > 0
                AND b.status_code <> 'paid' THEN 'expected_paid'
           ELSE NULL
       END AS diagnostic
FROM public.bills b
CROSS JOIN filter_params p
WHERE b.is_deleted = false
  AND (p.society_id IS NULL OR b.society_id = p.society_id)
  AND (p.flat_id IS NULL OR b.flat_id = p.flat_id)
  AND (
       b.amount = 0
    OR COALESCE(b.paid_amount, 0) < 0
    OR COALESCE(b.paid_amount, 0) > b.amount
    OR b.status_code = 'overdue'
    OR (COALESCE(b.paid_amount, 0) = 0 AND b.status_code <> 'unpaid')
    OR (COALESCE(b.paid_amount, 0) > 0 AND COALESCE(b.paid_amount, 0) < b.amount AND b.status_code <> 'partial')
    OR (COALESCE(b.paid_amount, 0) >= b.amount AND b.amount > 0 AND b.status_code <> 'paid')
  )
ORDER BY b.society_id, b.flat_id, b.period;


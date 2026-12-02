-- Read-only validation queries for Phase 2 Report Functions - Revision 2.
-- Replace society_id/date values as needed. These statements do not modify data.

-- 1. Confirm the Architecture B columns and active-payment population.
SELECT
    COUNT(*) AS payment_rows,
    COUNT(*) FILTER (WHERE receipt_id IS NULL) AS null_receipt_ids,
    COUNT(*) FILTER (WHERE is_deleted = false AND reversed_at IS NULL) AS active_rows,
    COUNT(*) FILTER (WHERE reversed_at IS NOT NULL) AS reversed_rows,
    COUNT(DISTINCT receipt_id) AS receipt_count
FROM public.maintenance_payments
WHERE society_id = 1;

-- 2. Bill-period reconciliation using active maintenance allocations only.
WITH alloc AS (
    SELECT mp.bill_id, SUM(mp.amount) AS allocated
    FROM public.maintenance_payments mp
    WHERE mp.society_id = 1
      AND mp.is_deleted = false
      AND mp.reversed_at IS NULL
      AND mp.bill_id IS NOT NULL
      AND mp.category = 'maintenance'::public.payment_category
    GROUP BY mp.bill_id
)
SELECT
    b.period,
    SUM(b.amount) AS billed,
    SUM(COALESCE(a.allocated, 0)) AS maintenance_allocated,
    SUM(GREATEST(b.amount - COALESCE(a.allocated, 0), 0)) AS outstanding,
    COUNT(*) FILTER (WHERE GREATEST(b.amount - COALESCE(a.allocated, 0), 0) > 0) AS pending_bills
FROM public.bills b
LEFT JOIN alloc a ON a.bill_id = b.id
WHERE b.society_id = 1
  AND b.is_deleted = false
  AND b.period IN ('2026-09', '2026-10')
GROUP BY b.period
ORDER BY b.period;

-- 3. Receipt-date cash totals, counted once per receipt ID.
SELECT
    cash_period,
    COUNT(*) AS receipt_count,
    SUM(receipt_amount) AS cash_received
FROM (
    SELECT receipt_id,
           to_char(MIN(payment_date), 'YYYY-MM') AS cash_period,
           SUM(amount) AS receipt_amount
    FROM public.maintenance_payments
    WHERE society_id = 1
      AND is_deleted = false
      AND reversed_at IS NULL
    GROUP BY receipt_id
) r
GROUP BY cash_period
ORDER BY cash_period;

-- 4. Opening-balance remaining amounts and active consumption.
SELECT
    a.flat_id,
    a.id AS adjustment_id,
    a.amount AS original_amount,
    a.remaining_amount,
    COALESCE(SUM(mp.amount) FILTER (
        WHERE mp.is_deleted = false AND mp.reversed_at IS NULL
    ), 0) AS active_consumption
FROM public.adjustments a
LEFT JOIN public.maintenance_payments mp ON mp.adjustment_id = a.id
WHERE a.society_id = 1
  AND a.entry_type = 'opening_balance'
  AND a.is_deleted = false
GROUP BY a.flat_id, a.id, a.amount, a.remaining_amount
ORDER BY a.flat_id, a.id;

-- 5. Compare live report outputs after applying Revision 2.
SELECT jsonb_build_object(
    'collection_summary', to_jsonb(public.get_collection_summary(1, '2026-09', '2026-10')),
    'dashboard', public.get_dashboard_data(1, '2026-09-01'::timestamp, '2026-10-31 23:59:59'::timestamp),
    'september', to_jsonb(public.get_monthly_report(1, 2026, 9)),
    'october', to_jsonb(public.get_monthly_report(1, 2026, 10)),
    'yearly', to_jsonb(public.get_yearly_report(1, 2026, 'calendar')),
    'defaulters', to_jsonb(public.get_defaulters_report(1, 0))
) AS reports;



-- 6. Known September-October discrepancy bills.
SELECT
    b.id AS bill_id,
    f.flat_no,
    b.period,
    b.amount,
    b.paid_amount AS stored_paid_amount,
    b.balance_amount AS stored_balance_amount,
    b.status_code,
    COALESCE(SUM(mp.amount) FILTER (
        WHERE mp.is_deleted = false
          AND mp.reversed_at IS NULL
          AND mp.category = 'maintenance'::public.payment_category
    ), 0) AS active_maintenance_allocated,
    GREATEST(
        b.amount - COALESCE(SUM(mp.amount) FILTER (
            WHERE mp.is_deleted = false
              AND mp.reversed_at IS NULL
              AND mp.category = 'maintenance'::public.payment_category
        ), 0),
        0
    ) AS calculated_outstanding
FROM public.bills b
JOIN public.flats f ON f.id = b.flat_id
LEFT JOIN public.maintenance_payments mp ON mp.bill_id = b.id
WHERE b.society_id = 1
  AND b.id IN (230, 232, 233, 234, 237, 239, 245, 246, 247, 248, 249, 251, 253, 255)
GROUP BY b.id, f.flat_no, b.period, b.amount, b.paid_amount, b.balance_amount, b.status_code
ORDER BY b.period, f.flat_no;


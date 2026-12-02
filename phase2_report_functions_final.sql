-- FlatLedger Phase 2 Report Functions - Final MVP Revision
-- Apply only after Architecture B receipt migration.
-- No payment, bill, receipt, or adjustment data changes are performed.
-- Active payment: is_deleted = false AND reversed_at IS NULL.
-- Historical receipt IDs are preserved; no historical grouping is inferred.

-- FlatLedger Phase 2 Report Functions - Revision 2
-- Review/apply only after add_payment_receipt_grouping.sql has been applied.
-- No payment, bill, receipt, or adjustment data is changed by this file.
-- Active payment rule: is_deleted = false AND reversed_at IS NULL.
-- Historical receipt IDs are preserved individually; no historical grouping is inferred.
-- The current bill status constraint permits unpaid, partial, paid, and overdue.
-- Soft-deleted bills are excluded; no unsupported cancelled status is assumed.
-- Cash totals remain receipt-date based; bill allocation calculations remain bill-based.

-- FlatLedger Phase 2 report-function corrections
-- Apply only after receipt grouping migration.
-- No payment, bill, or historical data changes are performed.
-- These definitions preserve the existing API JSON contracts.

CREATE OR REPLACE FUNCTION public.get_collection_summary(p_society_id bigint, p_start_period text DEFAULT NULL::text, p_end_period text DEFAULT NULL::text) RETURNS json
    LANGUAGE plpgsql STABLE
    AS $$
DECLARE
    v_result json;
BEGIN
    WITH billed AS (
        SELECT
            b.period,
            SUM(b.amount) AS total_billed,
            COUNT(*) AS flats_billed,
            COUNT(*) FILTER (WHERE GREATEST(b.amount - COALESCE((
                SELECT SUM(mp.amount)
                FROM maintenance_payments mp
                WHERE mp.bill_id = b.id
                  AND mp.is_deleted = false
                  AND mp.reversed_at IS NULL
                  AND mp.category = 'maintenance'::public.payment_category
            ), 0), 0) = 0) AS flats_paid,
            COUNT(*) FILTER (WHERE GREATEST(b.amount - COALESCE((
                SELECT SUM(mp.amount)
                FROM maintenance_payments mp
                WHERE mp.bill_id = b.id
                  AND mp.is_deleted = false
                  AND mp.reversed_at IS NULL
                  AND mp.category = 'maintenance'::public.payment_category
            ), 0), 0) > 0
              AND COALESCE((
                SELECT SUM(mp.amount)
                FROM maintenance_payments mp
                WHERE mp.bill_id = b.id
                  AND mp.is_deleted = false
                  AND mp.reversed_at IS NULL
                  AND mp.category = 'maintenance'::public.payment_category
              ), 0) > 0) AS flats_partial,
            COUNT(*) FILTER (WHERE COALESCE((
                SELECT SUM(mp.amount)
                FROM maintenance_payments mp
                WHERE mp.bill_id = b.id
                  AND mp.is_deleted = false
                  AND mp.reversed_at IS NULL
                  AND mp.category = 'maintenance'::public.payment_category
            ), 0) = 0) AS flats_unpaid,
            COUNT(*) FILTER (WHERE b.status_code = 'overdue'
              AND GREATEST(b.amount - COALESCE((
                SELECT SUM(mp.amount)
                FROM maintenance_payments mp
                WHERE mp.bill_id = b.id
                  AND mp.is_deleted = false
                  AND mp.reversed_at IS NULL
                  AND mp.category = 'maintenance'::public.payment_category
              ), 0), 0) > 0) AS flats_overdue
        FROM bills b
        WHERE b.society_id = p_society_id
          AND NOT b.is_deleted
          AND b.status_code <> 'cancelled'
          AND (p_start_period IS NULL OR b.period >= p_start_period)
          AND (p_end_period   IS NULL OR b.period <= p_end_period)
        GROUP BY b.period
    ),
    bill_outstanding AS (
        SELECT
            b.period,
            SUM(GREATEST(
                b.amount - COALESCE((
                    SELECT SUM(mp.amount)
                    FROM maintenance_payments mp
                    WHERE mp.bill_id = b.id
                      AND mp.is_deleted = false
                      AND mp.reversed_at IS NULL
                      AND mp.category = 'maintenance'::public.payment_category
                ), 0),
                0
            )) AS total_outstanding
        FROM bills b
        WHERE b.society_id = p_society_id
          AND NOT b.is_deleted
          AND b.status_code <> 'cancelled'
          AND (p_start_period IS NULL OR b.period >= p_start_period)
          AND (p_end_period IS NULL OR b.period <= p_end_period)
        GROUP BY b.period
    ),
    cash_received AS (
        SELECT
            to_char(r.payment_date, 'YYYY-MM') AS period,
            SUM(r.receipt_amount) AS cash_received
        FROM (
            SELECT receipt_id, MIN(payment_date) AS payment_date, SUM(amount) AS receipt_amount
            FROM maintenance_payments
            WHERE society_id = p_society_id
              AND is_deleted = false
              AND reversed_at IS NULL
            GROUP BY receipt_id
        ) r
        WHERE (p_start_period IS NULL OR to_char(r.payment_date, 'YYYY-MM') >= p_start_period)
          AND (p_end_period   IS NULL OR to_char(r.payment_date, 'YYYY-MM') <= p_end_period)
        GROUP BY to_char(r.payment_date, 'YYYY-MM')
    ),
    maintenance_allocated AS (
        SELECT
            b.period,
            SUM(mp.amount) AS maintenance_allocated
        FROM maintenance_payments mp
        JOIN bills b ON b.id = mp.bill_id
        WHERE mp.society_id = p_society_id
          AND mp.is_deleted = false
          AND mp.reversed_at IS NULL
          AND mp.bill_id IS NOT NULL
          AND LOWER(CAST(mp.category AS text)) = 'maintenance'
          AND b.is_deleted = false
          AND b.status_code <> 'cancelled'
          AND (p_start_period IS NULL OR b.period >= p_start_period)
          AND (p_end_period   IS NULL OR b.period <= p_end_period)
        GROUP BY b.period
    ),
    other_income AS (
        SELECT
            to_char(mp.payment_date, 'YYYY-MM') AS period,
            SUM(mp.amount) AS other_income
        FROM maintenance_payments mp
        WHERE mp.society_id = p_society_id
          AND mp.is_deleted = false
          AND mp.reversed_at IS NULL
          AND LOWER(CAST(mp.category AS text)) <> 'maintenance'
          AND (p_start_period IS NULL OR to_char(mp.payment_date, 'YYYY-MM') >= p_start_period)
          AND (p_end_period   IS NULL OR to_char(mp.payment_date, 'YYYY-MM') <= p_end_period)
        GROUP BY to_char(mp.payment_date, 'YYYY-MM')
    ),
    advances AS (
        SELECT
            to_char(mp.payment_date, 'YYYY-MM') AS period,
            SUM(mp.amount) AS advance_created
        FROM maintenance_payments mp
        WHERE mp.society_id = p_society_id
          AND mp.is_deleted = false
          AND mp.reversed_at IS NULL
          AND mp.bill_id IS NULL
          AND mp.adjustment_id IS NULL
          AND LOWER(CAST(mp.category AS text)) = 'maintenance'
          AND (p_start_period IS NULL OR to_char(mp.payment_date, 'YYYY-MM') >= p_start_period)
          AND (p_end_period   IS NULL OR to_char(mp.payment_date, 'YYYY-MM') <= p_end_period)
        GROUP BY to_char(mp.payment_date, 'YYYY-MM')
    ),
    merged AS (
        SELECT
            COALESCE(b.period, ma.period) AS period,
            COALESCE(b.total_billed, 0) AS total_billed,
            COALESCE(ma.maintenance_allocated, 0) AS total_collected,
            COALESCE(bo.total_outstanding, 0) AS total_outstanding,
            COALESCE(cr.cash_received, 0) AS cash_received,
            COALESCE(oi.other_income, 0) AS other_income,
            COALESCE(ad.advance_created, 0) AS advance_created,
            COALESCE(b.flats_billed, 0) AS flats_billed,
            COALESCE(b.flats_paid, 0) AS flats_paid,
            COALESCE(b.flats_partial, 0) AS flats_partial,
            COALESCE(b.flats_unpaid, 0) AS flats_unpaid,
            COALESCE(b.flats_overdue, 0) AS flats_overdue
        FROM billed b
        FULL OUTER JOIN maintenance_allocated ma ON ma.period = b.period
        FULL OUTER JOIN bill_outstanding bo ON bo.period = COALESCE(b.period, ma.period)
        LEFT JOIN cash_received cr ON cr.period = COALESCE(b.period, ma.period)
        LEFT JOIN other_income oi ON oi.period = COALESCE(b.period, ma.period)
        LEFT JOIN advances ad ON ad.period = COALESCE(b.period, ma.period)
    ),
    overall_summary AS (
        SELECT
            SUM(total_billed) AS total_billed,
            SUM(total_collected) AS total_collected,
            SUM(total_outstanding) AS total_outstanding,
            SUM(cash_received) AS cash_received,
            SUM(other_income) AS other_income,
            SUM(advance_created) AS advance_created,
            (
                SELECT COUNT(DISTINCT b.flat_id)
                FROM bills b
                WHERE b.society_id = p_society_id
                  AND b.is_deleted = false
                  AND (p_start_period IS NULL OR b.period >= p_start_period)
                  AND (p_end_period IS NULL OR b.period <= p_end_period)
            ) AS total_flats
        FROM merged
    )
    SELECT json_build_object(
        'total_billed', COALESCE(o.total_billed, 0),
        'total_collected', COALESCE(o.total_collected, 0),
        'total_outstanding', COALESCE(o.total_outstanding, 0),
        'cash_received', COALESCE(o.cash_received, 0),
        'maintenance_allocated', COALESCE(o.total_collected, 0),
        'other_income', COALESCE(o.other_income, 0),
        'advance_created', COALESCE(o.advance_created, 0),
        'total_flats', COALESCE(o.total_flats, 0),
        'collection_percentage',
            CASE
                WHEN COALESCE(o.total_billed, 0) = 0 THEN 0.00
                ELSE ROUND((COALESCE(o.total_collected, 0) / o.total_billed) * 100, 2)
            END,
        'periods',
            COALESCE(
                (
                    SELECT json_agg(
                        json_build_object(
                            'period', period,
                            'total_billed', total_billed,
                            'total_collected', total_collected,
                            'total_outstanding', total_outstanding,
                            'flats_billed', flats_billed,
                            'flats_paid', flats_paid,
                            'flats_partial', flats_partial,
                            'flats_unpaid', flats_unpaid,
                            'flats_overdue', flats_overdue
                        )
                        ORDER BY period DESC
                    )
                    FROM merged
                ),
                '[]'::json
            )
    )
    INTO v_result
    FROM overall_summary o;

    RETURN COALESCE(v_result, '{}'::json);
END;
$$;


ALTER FUNCTION public.get_collection_summary(p_society_id bigint, p_start_period text, p_end_period text) OWNER TO postgres;


CREATE OR REPLACE FUNCTION public.get_dashboard_data(p_society_id bigint, p_start_date timestamp without time zone DEFAULT NULL::timestamp without time zone, p_end_date timestamp without time zone DEFAULT NULL::timestamp without time zone) RETURNS jsonb
    LANGUAGE plpgsql STABLE
    AS $$
DECLARE
    v_start date;
    v_end   date;
BEGIN
    v_start := COALESCE(p_start_date::date, date_trunc('month', now())::date);
    v_end   := COALESCE(p_end_date::date, (date_trunc('month', now()) + interval '1 month - 1 day')::date);

    RETURN (
        WITH
        filtered_bills AS (
            SELECT *
            FROM bills
            WHERE society_id = p_society_id
              AND is_deleted = false
              AND status_code <> 'cancelled'
              AND to_date(period || '-01', 'YYYY-MM-DD')
                  BETWEEN date_trunc('month', v_start)::date
                      AND date_trunc('month', v_end)::date
        ),
        filtered_payments AS (
            SELECT *
            FROM maintenance_payments
            WHERE society_id = p_society_id
              AND is_deleted = false
              AND reversed_at IS NULL
        ),

        bill_allocations AS (
            SELECT bill_id, SUM(amount) AS allocated_amount
            FROM filtered_payments
            WHERE bill_id IS NOT NULL
              AND adjustment_id IS NULL
              AND LOWER(CAST(category AS text)) = 'maintenance'
            GROUP BY bill_id
        ),
        filtered_expenses AS (
            SELECT *
            FROM expenses
            WHERE society_id = p_society_id
              AND is_deleted = false
        ),

        base AS (
            SELECT COUNT(*) AS total_flats
            FROM flats
            WHERE society_id = p_society_id
              AND is_deleted = false
        ),

        billed AS (
            SELECT COALESCE(SUM(amount), 0) AS total_billed
            FROM filtered_bills
            WHERE status_code IN ('unpaid', 'partial', 'paid', 'overdue')
              AND to_date(period || '-01', 'YYYY-MM-DD')
                  BETWEEN date_trunc('month', v_start)::date
                      AND date_trunc('month', v_end)::date
        ),

        receipt_cash AS (
            SELECT COALESCE(SUM(r.receipt_amount), 0) AS cash_received
            FROM (
                SELECT receipt_id, MIN(payment_date)::date AS payment_date, SUM(amount) AS receipt_amount
                FROM filtered_payments
                GROUP BY receipt_id
            ) r
            WHERE r.payment_date BETWEEN v_start AND v_end
        ),

        maintenance_allocated AS (
            SELECT COALESCE(SUM(fp.amount), 0) AS total_collected
            FROM filtered_payments fp
            JOIN bills b ON b.id = fp.bill_id
            WHERE fp.bill_id IS NOT NULL
              AND fp.adjustment_id IS NULL
              AND LOWER(CAST(fp.category AS text)) = 'maintenance'
              AND b.is_deleted = false
              AND b.status_code <> 'cancelled'
              AND to_date(b.period || '-01', 'YYYY-MM-DD')
                    BETWEEN date_trunc('month', v_start)::date
                        AND date_trunc('month', v_end)::date
        ),

        other_income AS (
            SELECT COALESCE(SUM(fp.amount), 0) AS other_income
            FROM filtered_payments fp
            WHERE LOWER(CAST(fp.category AS text)) <> 'maintenance'
              AND fp.payment_date::date BETWEEN v_start AND v_end
        ),

        collection AS (
            SELECT
                ma.total_collected,
                oi.other_income,
                rc.cash_received
            FROM maintenance_allocated ma
            CROSS JOIN other_income oi
            CROSS JOIN receipt_cash rc
        ),

        expense AS (
            SELECT COALESCE(SUM(amount), 0) AS total_expense
            FROM filtered_expenses
            WHERE date_incurred BETWEEN v_start AND v_end
        ),

        period_bill_outstanding AS (
            SELECT COALESCE(SUM(GREATEST(fb.amount - COALESCE(pa.allocated_amount, 0), 0)), 0) AS amt
            FROM filtered_bills fb
            LEFT JOIN bill_allocations pa ON pa.bill_id = fb.id
            WHERE fb.status_code IN ('unpaid', 'partial', 'paid', 'overdue')
        ),

        opening_dues AS (
            SELECT COALESCE(SUM(remaining_amount), 0) AS amt
            FROM adjustments
            WHERE society_id = p_society_id
              AND entry_type = 'opening_balance'
              AND remaining_amount > 0
              AND is_deleted = false
        ),

        fund_entries AS (
            SELECT sfl.transaction_date::date AS entry_date,
                   sfl.amount AS signed_amount
            FROM society_fund_ledger sfl
            WHERE sfl.society_id = p_society_id
              AND sfl.entry_type = 'opening_fund'
              AND COALESCE(sfl.is_deleted, false) = false

            UNION ALL

            SELECT r.payment_date::date AS entry_date,
                   r.receipt_amount AS signed_amount
            FROM (
                SELECT receipt_id,
                       MIN(payment_date) AS payment_date,
                       SUM(amount) AS receipt_amount
                FROM filtered_payments
                GROUP BY receipt_id
            ) r

            UNION ALL

            SELECT fe.date_incurred::date AS entry_date,
                   -fe.amount AS signed_amount
            FROM filtered_expenses fe
        ),

        opening_fund_balance AS (
            SELECT COALESCE(SUM(signed_amount), 0) AS amt
            FROM fund_entries
            WHERE entry_date < v_start
        ),

        period_fund_inflow AS (
            SELECT COALESCE(SUM(signed_amount), 0) AS amt
            FROM fund_entries
            WHERE entry_date BETWEEN v_start AND v_end
              AND signed_amount > 0
        ),

        period_fund_outflow AS (
            SELECT COALESCE(SUM(ABS(signed_amount)), 0) AS amt
            FROM fund_entries
            WHERE entry_date BETWEEN v_start AND v_end
              AND signed_amount < 0
        ),

        closing_fund_balance AS (
            SELECT COALESCE(SUM(signed_amount), 0) AS amt
            FROM fund_entries
            WHERE entry_date <= v_end
        ),

        months AS (
            SELECT generate_series(
                       date_trunc('month', v_end) - interval '5 months',
                       date_trunc('month', v_end),
                       interval '1 month'
                   )::date AS m
        ),

        monthly_income AS (
            SELECT
                date_trunc('month', payment_date)::date AS m,
                COALESCE(SUM(receipt_amount), 0) AS income,
                0::numeric AS other_income
            FROM (
                SELECT receipt_id, MIN(payment_date)::date AS payment_date, SUM(amount) AS receipt_amount
                FROM filtered_payments
                WHERE LOWER(CAST(category AS text)) = 'maintenance'
                GROUP BY receipt_id
            ) receipts
            GROUP BY date_trunc('month', payment_date)::date
        ),

        monthly_other_income AS (
            SELECT date_trunc('month', payment_date)::date AS m,
                   COALESCE(SUM(amount), 0) AS other_income
            FROM filtered_payments
            WHERE LOWER(CAST(category AS text)) <> 'maintenance'
            GROUP BY 1
        ),

        monthly_expense AS (
            SELECT date_trunc('month', date_incurred)::date AS m,
                   SUM(amount) AS expense
            FROM filtered_expenses
            GROUP BY 1
        ),

        monthly AS (
            SELECT
                to_char(m.m, 'Mon YYYY') AS label,
                COALESCE(i.income, 0) AS income,
                COALESCE(oi.other_income, 0) AS other_income,
                COALESCE(e.expense, 0) AS expense,
                m.m AS month_ymd
            FROM months m
            LEFT JOIN monthly_income i ON i.m = m.m
            LEFT JOIN monthly_other_income oi ON oi.m = m.m
            LEFT JOIN monthly_expense e ON e.m = m.m
        ),

        expense_breakdown AS (
            SELECT
                COALESCE(ec.display_name, 'Other') AS category,
                SUM(fe.amount) AS amt
            FROM filtered_expenses fe
            LEFT JOIN expense_categories ec ON ec.code = fe.category_code
            WHERE fe.date_incurred BETWEEN v_start AND v_end
            GROUP BY ec.display_name
        ),

        total_exp_cat AS (
            SELECT COALESCE(SUM(amt), 0) AS total_amt
            FROM expense_breakdown
        ),

        all_defaulters AS (
            SELECT f.flat_no,
                   COALESCE(bill_dues.amt, 0) AS outstanding
            FROM flats f
            LEFT JOIN (
                SELECT fb.flat_id,
                       SUM(GREATEST(fb.amount - COALESCE(pa.allocated_amount, 0), 0)) AS amt
                FROM filtered_bills fb
                LEFT JOIN bill_allocations pa ON pa.bill_id = fb.id
                GROUP BY fb.flat_id
            ) bill_dues ON bill_dues.flat_id = f.id
            WHERE f.society_id = p_society_id
              AND f.is_deleted = false
              AND COALESCE(bill_dues.amt, 0) > 0
        ),

        pending_flats AS (
            SELECT COUNT(*) AS cnt
            FROM all_defaulters
        ),

        defaulters AS (
            SELECT flat_no, outstanding
            FROM all_defaulters
            ORDER BY outstanding DESC
            LIMIT 5
        ),

        recent_payments AS (
            SELECT amount, dt, description
            FROM (
                SELECT
                    SUM(p.amount) AS amount,
                    MIN(p.payment_date) AS dt,
                    CASE
                        WHEN COUNT(DISTINCT p.flat_id) = 1 THEN COALESCE(MAX(f.flat_no::text), 'Unknown Flat')
                        ELSE 'Multiple flats'
                    END AS description
                FROM filtered_payments p
                LEFT JOIN flats f ON f.id = p.flat_id
                GROUP BY COALESCE(p.receipt_id::text, 'legacy-' || p.id::text)
            ) receipts
            WHERE dt::date BETWEEN v_start AND v_end
        ),

        recent AS (
            SELECT 'payment'::text AS type, amount, dt, description
            FROM recent_payments

            UNION ALL

            SELECT
                'expense'::text AS type,
                e.amount,
                e.date_incurred,
                COALESCE(e.description, 'Expense')
            FROM filtered_expenses e
            WHERE e.date_incurred BETWEEN v_start AND v_end
        ),

        insights_cte AS (
            WITH last_two AS (
                SELECT *
                FROM monthly
                ORDER BY month_ymd DESC
                LIMIT 2
            ),
            calc AS (
                SELECT
                    MAX(CASE WHEN rn = 1 THEN expense END) AS current_expense,
                    MAX(CASE WHEN rn = 2 THEN expense END) AS previous_expense,
                    MAX(CASE WHEN rn = 1 THEN income END) AS current_income
                FROM (
                    SELECT *, ROW_NUMBER() OVER (ORDER BY month_ymd DESC) AS rn
                    FROM last_two
                ) t
            ),
            top_cat AS (
                SELECT category, amt
                FROM expense_breakdown
                ORDER BY amt DESC
                LIMIT 1
            )
            SELECT ARRAY_REMOVE(ARRAY[
                CASE
                    WHEN previous_expense > 0 AND current_expense > previous_expense
                    THEN 'Expenses increased ' ||
                         ROUND(((current_expense - previous_expense) * 100.0 / previous_expense), 1) ||
                         '% vs last month'
                END,
                CASE
                    WHEN total_exp_cat.total_amt > 0
                    THEN (SELECT category FROM top_cat) || ' is ' ||
                         ROUND((SELECT amt FROM top_cat) * 100.0 / total_exp_cat.total_amt, 0) ||
                         '% of total expenses'
                END,
                CASE
                    WHEN collection.cash_received < expense.total_expense
                    THEN 'Expenses exceeded collections by Rs.' ||
                         (expense.total_expense - collection.cash_received)
                END
            ], NULL) AS insights
            FROM calc, total_exp_cat, collection, expense
        )

        SELECT jsonb_build_object(
            'period', jsonb_build_object(
                'start', v_start,
                'end', v_end
            ),
            'snapshot', jsonb_build_object(
                'total_flats', base.total_flats,
                'total_billed', billed.total_billed,
                'total_collected', collection.total_collected,
                'cash_received', collection.cash_received,
                'other_income', collection.other_income,
                'collection_rate',
                    CASE
                        WHEN billed.total_billed = 0 THEN 0
                        ELSE ROUND((collection.total_collected / billed.total_billed) * 100, 2)
                    END,
                'pending_flats_count', pending_flats.cnt,
                'period_bill_outstanding', period_bill_outstanding.amt,
                'opening_dues_remaining', opening_dues.amt,
                'total_member_outstanding', period_bill_outstanding.amt,
                'total_expense', expense.total_expense,
                'net_cash_flow', collection.cash_received - expense.total_expense,
                'opening_fund_balance', opening_fund_balance.amt,
                'period_fund_inflow', period_fund_inflow.amt,
                'period_fund_outflow', period_fund_outflow.amt,
                'closing_fund_balance', closing_fund_balance.amt,
                'present_balance', closing_fund_balance.amt,
                'bill_outstanding', period_bill_outstanding.amt,
                'bank_balance', closing_fund_balance.amt
            ),
            'trend_meta', jsonb_build_object(
                'window_months', 6,
                'end_month', to_char(date_trunc('month', v_end), 'YYYY-MM')
            ),
            'trends', (
                SELECT COALESCE(
                    jsonb_agg(
                        jsonb_build_object(
                            'label', label,
                            'income', income,
                            'other_income', other_income,
                            'expense', expense
                        )
                        ORDER BY month_ymd
                    ),
                    '[]'
                )
                FROM monthly
            ),
            'expense_breakdown', (
                SELECT COALESCE(
                    jsonb_agg(
                        jsonb_build_object(
                            'category', category,
                            'amount', amt,
                            'percentage',
                                CASE
                                    WHEN total_exp_cat.total_amt = 0 THEN 0
                                    ELSE ROUND((amt / total_exp_cat.total_amt) * 100, 2)
                                END
                        )
                    ),
                    '[]'
                )
                FROM expense_breakdown, total_exp_cat
            ),
            'top_defaulters', (
                SELECT COALESCE(jsonb_agg(d), '[]')
                FROM defaulters d
            ),
            'recent_activity', (
                SELECT COALESCE(
                    jsonb_agg(
                        jsonb_build_object(
                            'type', type,
                            'amount', amount,
                            'date', dt,
                            'description', description
                        )
                    ),
                    '[]'
                )
                FROM (
                    SELECT * FROM recent
                    ORDER BY dt DESC
                    LIMIT 10
                ) x
            ),
            'insights', (
                SELECT insights FROM insights_cte
            )
        )
        FROM base, billed, collection, expense,
             period_bill_outstanding,
             opening_dues,
             opening_fund_balance, period_fund_inflow, period_fund_outflow, closing_fund_balance,
             pending_flats
    );
END;
$$;


ALTER FUNCTION public.get_dashboard_data(p_society_id bigint, p_start_date timestamp without time zone, p_end_date timestamp without time zone) OWNER TO postgres;


CREATE OR REPLACE FUNCTION public.get_defaulters_report(p_society_id bigint, p_min_outstanding numeric DEFAULT 0) RETURNS json
    LANGUAGE plpgsql STABLE
    AS $$DECLARE v_result json;
BEGIN
    SELECT COALESCE(json_agg(
        json_build_object(
            'flat_no',           f.flat_no,
            'owner_name',        COALESCE(f.owner_name, 'Unknown'),
            'contact_mobile',    f.contact_mobile,
            'total_billed',      COALESCE(d.total_billed, 0),
            'total_paid',        COALESCE(d.total_paid, 0),
            'total_outstanding', COALESCE(d.total_outstanding, 0),
            'pending_months',    COALESCE(d.pending_months, 0),
            'total_months',      COALESCE(d.total_months, 0),
            'oldest_due_period', d.oldest_due_period,
            'latest_due_period', d.latest_due_period
        ) ORDER BY d.total_outstanding DESC
    ), '[]'::json)
    INTO v_result
    FROM flats f
    JOIN (
        SELECT
            b.flat_id,
            SUM(b.amount) AS total_billed,
            SUM(COALESCE(pa.paid_amount, 0)) AS total_paid,
            SUM(GREATEST(b.amount - COALESCE(pa.paid_amount, 0), 0)) AS total_outstanding,
            COUNT(*) AS total_months,
            COUNT(*) FILTER (WHERE GREATEST(b.amount - COALESCE(pa.paid_amount, 0), 0) > 0) AS pending_months,
            MIN(b.period) FILTER (WHERE GREATEST(b.amount - COALESCE(pa.paid_amount, 0), 0) > 0) AS oldest_due_period,
            MAX(b.period) FILTER (WHERE GREATEST(b.amount - COALESCE(pa.paid_amount, 0), 0) > 0) AS latest_due_period
        FROM bills b
        LEFT JOIN (
            SELECT bill_id, SUM(amount) AS paid_amount
            FROM maintenance_payments
            WHERE is_deleted = false
              AND reversed_at IS NULL
              AND bill_id IS NOT NULL
              AND LOWER(CAST(category AS text)) = 'maintenance'
            GROUP BY bill_id
        ) pa ON pa.bill_id = b.id
        WHERE b.society_id = p_society_id
          AND NOT b.is_deleted
          AND b.status_code <> 'cancelled'
          AND COALESCE(
              b.due_date,
              (to_date(b.period || '-01', 'YYYY-MM-DD') + interval '1 month - 1 day')::date
          ) <= CURRENT_DATE
        GROUP BY flat_id
        HAVING SUM(GREATEST(b.amount - COALESCE(pa.paid_amount, 0), 0)) > COALESCE(p_min_outstanding, 0)
    ) d ON f.id = d.flat_id
    WHERE f.society_id = p_society_id AND NOT f.is_deleted;

    RETURN COALESCE(v_result, '[]'::json);
END;$$;


ALTER FUNCTION public.get_defaulters_report(p_society_id bigint, p_min_outstanding numeric) OWNER TO postgres;


CREATE OR REPLACE FUNCTION public.get_monthly_report(p_society_id bigint, p_year integer, p_month integer) RETURNS json
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_period         text;
    v_start_date     date;
    v_end_date       date;
    v_end_exclusive  date;
    v_society_name   text;

    v_opening_bal    numeric := 0;
    v_collected      numeric := 0;
    v_cash_received  numeric := 0;
    v_other_income   numeric := 0;
    v_expenses       numeric := 0;
    v_closing_bal    numeric := 0;

    v_total_flats    int     := 0;
    v_paid_count     int     := 0;
    v_pending_count  int     := 0;
    v_total_billed   numeric := 0;
    v_pending_amount numeric := 0;
    v_collection_eff numeric := 0;

    v_flat_rows    json;
    v_expense_rows json;
    v_income_rows  json;
    v_summary      text;
    v_alerts       json;

BEGIN
    v_period     := to_char(p_year, 'FM0000') || '-' || to_char(p_month, 'FM00');
    v_start_date := make_date(p_year, p_month, 1);
    v_end_date   := (v_start_date + interval '1 month - 1 day')::date;
    v_end_exclusive := v_end_date + 1;

    SELECT s.name
    INTO   v_society_name
    FROM   societies s
    WHERE  s.id = p_society_id
      AND  s.is_deleted = false;

    IF v_society_name IS NULL THEN
        RETURN '{}'::json;
    END IF;

    SELECT
        COALESCE(seed.opening_fund, 0)
        + COALESCE(prior_pay.collected, 0)
        - COALESCE(prior_exp.spent, 0)
    INTO v_opening_bal
    FROM (
        SELECT COALESCE(SUM(sfl.amount), 0) AS opening_fund
        FROM   society_fund_ledger sfl
        WHERE  sfl.society_id = p_society_id
          AND  sfl.is_deleted = false
          AND  sfl.entry_type = 'opening_fund'
    ) seed
    CROSS JOIN (
        SELECT COALESCE(SUM(r.receipt_amount), 0) AS collected
        FROM (
            SELECT receipt_id, SUM(amount) AS receipt_amount, MIN(payment_date) AS payment_date
            FROM maintenance_payments
            WHERE society_id = p_society_id
              AND is_deleted = false
              AND reversed_at IS NULL
            GROUP BY receipt_id
        ) r
        WHERE r.payment_date < v_start_date::timestamp
    ) prior_pay
    CROSS JOIN (
        SELECT COALESCE(SUM(e.amount), 0) AS spent
        FROM   expenses e
        WHERE  e.society_id    = p_society_id
          AND  e.is_deleted    = false
          AND  e.date_incurred < v_start_date
    ) prior_exp;

    SELECT COALESCE(SUM(mp.amount), 0)
    INTO   v_collected
    FROM maintenance_payments mp
    JOIN bills b ON b.id = mp.bill_id
    WHERE mp.society_id = p_society_id
      AND mp.is_deleted = false
      AND mp.reversed_at IS NULL
      AND mp.bill_id IS NOT NULL
      AND LOWER(CAST(mp.category AS text)) = 'maintenance'
      AND b.is_deleted = false
      AND b.status_code <> 'cancelled'
      AND b.period = v_period;

    SELECT COALESCE(SUM(r.receipt_amount), 0)
    INTO v_cash_received
    FROM (
        SELECT receipt_id, SUM(amount) AS receipt_amount, MIN(payment_date) AS payment_date
        FROM maintenance_payments
        WHERE society_id = p_society_id
          AND is_deleted = false
          AND reversed_at IS NULL
        GROUP BY receipt_id
    ) r
    WHERE r.payment_date >= v_start_date::timestamp
      AND r.payment_date < v_end_exclusive::timestamp;

    SELECT COALESCE(SUM(e.amount), 0)
    INTO   v_expenses
    FROM   expenses e
    WHERE  e.society_id    = p_society_id
      AND  e.is_deleted    = false
      AND  e.date_incurred BETWEEN v_start_date AND v_end_date;

    SELECT COALESCE(SUM(r.amount), 0)
    INTO   v_other_income
    FROM maintenance_payments r
    WHERE r.society_id = p_society_id
      AND r.is_deleted = false
      AND r.reversed_at IS NULL
      AND LOWER(CAST(r.category AS text)) <> 'maintenance'
      AND r.payment_date >= v_start_date::timestamp
      AND r.payment_date < v_end_exclusive::timestamp;

    v_closing_bal := v_opening_bal + v_cash_received - v_expenses;

    SELECT COUNT(*)
    INTO   v_total_flats
    FROM   flats f
    WHERE  f.society_id = p_society_id
      AND  f.is_deleted = false;

    SELECT
        json_agg(row_to_json(fd) ORDER BY fd.flat_no),
        COUNT(*) FILTER (WHERE fd.status = 'paid' OR fd.status = 'current_paid'),
        COUNT(*) FILTER (WHERE fd.status IN ('partial','unpaid')),
        COALESCE(SUM(fd.current_bill), 0),
        COALESCE(SUM(CASE WHEN fd.status IN ('partial','unpaid') THEN fd.balance_amount END), 0)
    INTO
        v_flat_rows,
        v_paid_count,
        v_pending_count,
        v_total_billed,
        v_pending_amount
    FROM (
        WITH opening_agg AS (
            SELECT
                a.flat_id,
                COALESCE(SUM(a.remaining_amount), 0) AS adj_original
            FROM   adjustments a
            WHERE  a.society_id = p_society_id
              AND  a.entry_type = 'opening_balance'
              AND  a.is_deleted = false
            GROUP  BY a.flat_id
        ),
        bill_agg AS (
            SELECT
                b.flat_id,
                COALESCE(SUM(CASE WHEN b.period <  v_period THEN b.amount END), 0) AS prior_billed,
                COALESCE(SUM(CASE WHEN b.period =  v_period THEN b.amount END), 0) AS current_billed,
                COALESCE(SUM(CASE WHEN b.period <= v_period THEN b.amount END), 0) AS total_billed
            FROM   bills b
            WHERE  b.society_id = p_society_id
              AND  b.is_deleted  = false
              AND  b.status_code <> 'cancelled'
            GROUP  BY b.flat_id
        ),
        payment_agg AS (
            SELECT
                mp.flat_id,
                COALESCE(SUM(CASE WHEN b.period < v_period THEN mp.amount ELSE 0 END), 0) AS prior_paid,
                COALESCE(SUM(CASE WHEN b.period = v_period THEN mp.amount ELSE 0 END), 0) AS current_paid,
                COALESCE(SUM(CASE WHEN b.period <= v_period THEN mp.amount ELSE 0 END), 0) AS total_paid
            FROM   maintenance_payments mp
            JOIN   bills b ON b.id = mp.bill_id
            WHERE  mp.society_id = p_society_id
              AND  mp.is_deleted  = false
              AND  mp.reversed_at IS NULL
              AND  mp.bill_id IS NOT NULL
              AND  LOWER(CAST(mp.category AS text)) = 'maintenance'
              AND  b.is_deleted = false
              AND  b.status_code <> 'cancelled'
            GROUP  BY mp.flat_id
        )
        SELECT
            f.flat_no,
            f.owner_name,
            (   COALESCE(oa.adj_original, 0)
              + COALESCE(ba.prior_billed, 0)
              - COALESCE(pa.prior_paid,   0)
            ) AS opening_balance,
            COALESCE(ba.current_billed, 0) AS current_bill,
            COALESCE(pa.current_paid,   0) AS current_paid,
            (   COALESCE(oa.adj_original, 0)
              + COALESCE(ba.prior_billed, 0)
              - COALESCE(pa.prior_paid,   0)
              + COALESCE(ba.current_billed, 0)
            ) AS total_due,
            (   COALESCE(oa.adj_original, 0)
              + COALESCE(ba.total_billed,  0)
              - COALESCE(pa.total_paid,    0)
            ) AS balance_amount,
            CASE
              WHEN (COALESCE(oa.adj_original, 0) + COALESCE(ba.total_billed, 0) - COALESCE(pa.total_paid, 0)) <= 0
                THEN 'paid'
              WHEN COALESCE(ba.current_billed, 0) = 0
               AND (COALESCE(oa.adj_original, 0) + COALESCE(ba.total_billed, 0) - COALESCE(pa.total_paid, 0)) > 0
                THEN 'unpaid'
              WHEN COALESCE(pa.current_paid, 0) >= COALESCE(ba.current_billed, 0)
               AND COALESCE(ba.current_billed, 0) > 0
               AND (COALESCE(oa.adj_original, 0) + COALESCE(ba.total_billed, 0) - COALESCE(pa.total_paid, 0)) > 0
                THEN 'current_paid'
              WHEN COALESCE(pa.current_paid, 0) > 0
                THEN 'partial'
              ELSE 'unpaid'
            END AS status
        FROM   flats f
        LEFT   JOIN opening_agg oa ON oa.flat_id = f.id
        LEFT   JOIN bill_agg    ba ON ba.flat_id = f.id
        LEFT   JOIN payment_agg pa ON pa.flat_id = f.id
        WHERE  f.society_id = p_society_id
          AND  f.is_deleted  = false
    ) fd;

    v_collection_eff :=
        CASE WHEN v_total_billed > 0
             THEN ROUND((v_collected / v_total_billed) * 100, 2)
             ELSE 0
        END;

    SELECT json_agg(row_to_json(d))
    INTO   v_expense_rows
    FROM (
        SELECT
            e.date_incurred                            AS date_incurred,
            COALESCE(ec.display_name, e.category_code) AS category_name,
            NULLIF(trim(e.description), '')            AS description,
            e.amount                                   AS total_amount
        FROM   expenses e
        LEFT   JOIN expense_categories ec ON ec.code = e.category_code
        WHERE  e.society_id    = p_society_id
          AND  e.is_deleted    = false
          AND  e.date_incurred BETWEEN v_start_date AND v_end_date
        ORDER  BY e.date_incurred ASC, category_name, COALESCE(NULLIF(trim(e.description), ''), ''), e.id ASC
    ) d;

    SELECT json_agg(row_to_json(d))
    INTO   v_income_rows
    FROM (
        SELECT
            f.flat_no                                    AS flat_no,
            f.owner_name                                 AS owner_name,
            f.tenant_name                                AS tenant_name,
            mp.payment_date                              AS date_paid,
            CASE mp.category::text
                WHEN 'maintenance' THEN 'Maintenance'
                WHEN 'lift_usage_charges' THEN 'Lift Usage Charges'
                WHEN 'parking_income' THEN 'Parking Income'
                WHEN 'bank_interest' THEN 'Bank Interest'
                WHEN 'other_income' THEN 'Other Income'
                ELSE initcap(replace(mp.category::text, '_', ' '))
            END AS category_name,
            COALESCE(NULLIF(trim(mp.notes), ''), NULLIF(trim(mp.reference_number), ''), 'Income') AS description,
            mp.amount                                    AS amount
        FROM   maintenance_payments mp
        LEFT   JOIN flats f ON f.id = mp.flat_id
        WHERE  mp.society_id = p_society_id
          AND  mp.is_deleted = false
          AND  mp.reversed_at IS NULL
          AND  mp.payment_date >= v_start_date::timestamp
          AND  mp.payment_date <  v_end_exclusive::timestamp
          AND  LOWER(CAST(mp.category AS text)) <> 'maintenance'
        ORDER  BY mp.payment_date ASC, category_name, COALESCE(NULLIF(trim(mp.notes), ''), ''), mp.id ASC
    ) d;

    v_summary :=
        'Total maintenance collection ÃƒÂ¢Ã¢â‚¬Å¡Ã‚Â¹' || v_collected ||
        ', other income ÃƒÂ¢Ã¢â‚¬Å¡Ã‚Â¹'               || v_other_income ||
        ', expenses ÃƒÂ¢Ã¢â‚¬Å¡Ã‚Â¹'                   || v_expenses    ||
        '. '                             || v_pending_count || ' flat(s) have pending dues.';

    v_alerts :=
        CASE WHEN v_pending_count > 0
             THEN json_build_array(v_pending_count || ' flat(s) have pending payments')
             ELSE json_build_array('All flats have cleared dues')
        END;

    RETURN json_build_object(
        'society_name',  v_society_name,
        'period_label',  trim(to_char(v_start_date, 'Month')) || ' ' || p_year::text,

        'fund_position', json_build_object(
            'opening_balance', v_opening_bal,
            'collected',       v_collected,
            'cash_received',   v_cash_received,
            'expenses',        v_expenses,
            'closing_balance', v_closing_bal
        ),

        'payment_summary', json_build_object(
            'total_flats',           v_total_flats,
            'paid',                  v_paid_count,
            'pending',               v_pending_count,
            'total_billed',          v_total_billed,
            'total_collected',       v_collected,
            'cash_received',         v_cash_received,
            'pending_amount',        v_pending_amount,
            'collection_efficiency', v_collection_eff,
            'other_income',          v_other_income
        ),

        'flat_details',  COALESCE(v_flat_rows,   '[]'::json),
        'expenses',      COALESCE(v_expense_rows, '[]'::json),
        'income_details', COALESCE(v_income_rows, '[]'::json),
        'summary',       v_summary,
        'alerts',        v_alerts
    );

END;
$$;


ALTER FUNCTION public.get_monthly_report(p_society_id bigint, p_year integer, p_month integer) OWNER TO postgres;


CREATE OR REPLACE FUNCTION public.get_yearly_report(p_society_id bigint, p_year integer, p_year_type text DEFAULT 'calendar'::text) RETURNS json
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_start_date   date;
    v_end_date     date;
    v_end_exclusive date;
    v_year_label   text;
    v_society_name text;

    v_opening_bal  numeric := 0;
    v_collected    numeric := 0;
    v_cash_received numeric := 0;
    v_other_income numeric := 0;
    v_expenses     numeric := 0;
    v_total_billed numeric := 0;
    v_closing_bal  numeric := 0;

    v_month_rows   json;
    v_expense_rows json;
    v_summary      text;
    v_alerts       json;
BEGIN
    IF lower(COALESCE(p_year_type, 'calendar')) = 'financial' THEN
        v_start_date := make_date(p_year - 1, 4, 1);
        v_end_date   := make_date(p_year, 3, 31);
        v_year_label := 'FY ' || (p_year - 1)::text || '-' || right(p_year::text, 2);
    ELSE
        v_start_date := make_date(p_year, 1, 1);
        v_end_date   := make_date(p_year, 12, 31);
        v_year_label := p_year::text;
    END IF;

    v_end_exclusive := v_end_date + 1;

    SELECT name
    INTO v_society_name
    FROM societies
    WHERE id = p_society_id
      AND is_deleted = false;

    IF v_society_name IS NULL THEN
        RETURN '{}'::json;
    END IF;

    SELECT
        COALESCE(seed.opening_fund, 0)
        + COALESCE(prior_pay.collected, 0)
        - COALESCE(prior_exp.spent, 0)
    INTO v_opening_bal
    FROM (
        SELECT COALESCE(SUM(amount), 0) AS opening_fund
        FROM society_fund_ledger
        WHERE society_id = p_society_id
          AND is_deleted = false
          AND entry_type = 'opening_fund'
    ) seed
    CROSS JOIN (
        SELECT COALESCE(SUM(r.receipt_amount), 0) AS collected
        FROM (
            SELECT receipt_id, SUM(amount) AS receipt_amount, MIN(payment_date) AS payment_date
            FROM maintenance_payments
            WHERE society_id = p_society_id
              AND is_deleted = false
              AND reversed_at IS NULL
            GROUP BY receipt_id
        ) r
        WHERE r.payment_date < v_start_date::timestamp
    ) prior_pay
    CROSS JOIN (
        SELECT COALESCE(SUM(amount), 0) AS spent
        FROM expenses
        WHERE society_id = p_society_id
          AND is_deleted = false
          AND date_incurred < v_start_date
    ) prior_exp;

    SELECT COALESCE(SUM(mp.amount), 0)
    INTO v_collected
    FROM maintenance_payments mp
    JOIN bills b ON b.id = mp.bill_id
    WHERE mp.society_id = p_society_id
      AND mp.is_deleted = false
      AND mp.reversed_at IS NULL
      AND mp.bill_id IS NOT NULL
      AND LOWER(CAST(mp.category AS text)) = 'maintenance'
      AND b.is_deleted = false
      AND b.status_code <> 'cancelled'
      AND b.period >= to_char(v_start_date, 'YYYY-MM')
      AND b.period <= to_char(v_end_date, 'YYYY-MM');

    SELECT COALESCE(SUM(r.receipt_amount), 0)
    INTO v_cash_received
    FROM (
        SELECT receipt_id, SUM(amount) AS receipt_amount, MIN(payment_date) AS payment_date
        FROM maintenance_payments
        WHERE society_id = p_society_id
          AND is_deleted = false
          AND reversed_at IS NULL
        GROUP BY receipt_id
    ) r
    WHERE r.payment_date >= v_start_date::timestamp
      AND r.payment_date < v_end_exclusive::timestamp;

    SELECT COALESCE(SUM(mp.amount), 0)
    INTO v_other_income
    FROM maintenance_payments mp
    WHERE mp.society_id = p_society_id
      AND mp.is_deleted = false
      AND mp.reversed_at IS NULL
      AND LOWER(CAST(mp.category AS text)) <> 'maintenance'
      AND mp.payment_date >= v_start_date::timestamp
      AND mp.payment_date < v_end_exclusive::timestamp;

    SELECT COALESCE(SUM(amount), 0)
    INTO v_expenses
    FROM expenses
    WHERE society_id = p_society_id
      AND is_deleted = false
      AND date_incurred BETWEEN v_start_date AND v_end_date;

    SELECT COALESCE(SUM(amount), 0)
    INTO v_total_billed
    FROM bills
    WHERE society_id = p_society_id
      AND is_deleted = false
      AND status_code <> 'cancelled'
      AND period >= to_char(v_start_date, 'YYYY-MM')
      AND period <= to_char(v_end_date, 'YYYY-MM');

    v_closing_bal := v_opening_bal + v_cash_received - v_expenses;

    SELECT json_agg(row_to_json(d) ORDER BY d.month_start)
    INTO v_month_rows
    FROM (
        SELECT
            m.month_start,
            trim(to_char(m.month_start, 'Month')) || ' ' || to_char(m.month_start, 'YYYY') AS month_label,
            COALESCE(billed.total_billed, 0) AS billed,
            COALESCE(col.total_collected, 0) AS collected,
            COALESCE(cash.cash_received, 0) AS cash_received,
            COALESCE(oi.other_income, 0) AS other_income,
            COALESCE(exp.total_expenses, 0) AS expenses,
            COALESCE(cash.cash_received, 0) - COALESCE(exp.total_expenses, 0) AS net,
            CASE
                WHEN COALESCE(cash.cash_received, 0) - COALESCE(exp.total_expenses, 0) >= 0
                THEN 'surplus'
                ELSE 'deficit'
            END AS month_status
        FROM (
            SELECT generate_series(
                date_trunc('month', v_start_date)::date,
                date_trunc('month', v_end_date)::date,
                '1 month'
            )::date AS month_start
        ) m
        LEFT JOIN (
            SELECT period, SUM(amount) AS total_billed
            FROM bills
            WHERE society_id = p_society_id AND is_deleted = false AND status_code <> 'cancelled'
            GROUP BY period
        ) billed ON billed.period = to_char(m.month_start, 'YYYY-MM')
        LEFT JOIN (
            SELECT b.period,
                   SUM(mp.amount) AS total_collected
            FROM maintenance_payments mp
            JOIN bills b ON b.id = mp.bill_id
            WHERE mp.society_id = p_society_id
              AND mp.is_deleted = false
              AND mp.reversed_at IS NULL
              AND mp.bill_id IS NOT NULL
              AND LOWER(CAST(mp.category AS text)) = 'maintenance'
              AND b.is_deleted = false
              AND b.status_code <> 'cancelled'
            GROUP BY b.period
        ) col ON col.period = to_char(m.month_start, 'YYYY-MM')
        LEFT JOIN (
            SELECT to_char(r.payment_date, 'YYYY-MM') AS period,
                   SUM(receipt_amount) AS cash_received
            FROM (
                SELECT receipt_id, MIN(payment_date) AS payment_date, SUM(amount) AS receipt_amount
                FROM maintenance_payments
                WHERE society_id = p_society_id
                  AND is_deleted = false
                  AND reversed_at IS NULL
                GROUP BY receipt_id
            ) r
            GROUP BY to_char(r.payment_date, 'YYYY-MM')
        ) cash ON cash.period = to_char(m.month_start, 'YYYY-MM')
        LEFT JOIN (
            SELECT to_char(payment_date, 'YYYY-MM') AS period,
                   SUM(amount) AS other_income
            FROM maintenance_payments
            WHERE society_id = p_society_id
              AND is_deleted = false
              AND reversed_at IS NULL
              AND LOWER(CAST(category AS text)) <> 'maintenance'
            GROUP BY 1
        ) oi ON oi.period = to_char(m.month_start, 'YYYY-MM')
        LEFT JOIN (
            SELECT to_char(date_incurred, 'YYYY-MM') AS period,
                   SUM(amount) AS total_expenses
            FROM expenses
            WHERE society_id = p_society_id AND is_deleted = false
            GROUP BY 1
        ) exp ON exp.period = to_char(m.month_start, 'YYYY-MM')
    ) d;

    SELECT json_agg(row_to_json(d))
    INTO v_expense_rows
    FROM (
        SELECT
            e.date_incurred AS date_incurred,
            COALESCE(ec.display_name, e.category_code) AS category_name,
            NULLIF(trim(e.description), '') AS description,
            e.amount AS total_amount
        FROM expenses e
        LEFT JOIN expense_categories ec ON ec.code = e.category_code
        WHERE e.society_id = p_society_id
          AND e.is_deleted = false
          AND e.date_incurred BETWEEN v_start_date AND v_end_date
        ORDER BY e.date_incurred ASC, category_name, COALESCE(NULLIF(trim(e.description), ''), ''), e.id ASC
    ) d;

    v_summary :=
        'Total collected ÃƒÂ¢Ã¢â‚¬Å¡Ã‚Â¹' || v_collected ||
        ', total expenses ÃƒÂ¢Ã¢â‚¬Å¡Ã‚Â¹' || v_expenses ||
        '. Closing balance ÃƒÂ¢Ã¢â‚¬Å¡Ã‚Â¹' || v_closing_bal || '.';

    v_alerts :=
        CASE
            WHEN v_closing_bal >= 0
                THEN json_build_array('Funds are sufficient for maintenance')
            ELSE json_build_array('Attention: Negative balance ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â review expenses')
        END;

    RETURN json_build_object(
        'society_name', v_society_name,
        'year_label', v_year_label,
        'fund_position', json_build_object(
            'opening_balance', v_opening_bal,
            'total_billed', v_total_billed,
            'total_collected', v_collected,
            'cash_received', v_cash_received,
            'other_income', v_other_income,
            'total_expenses', v_expenses,
            'closing_balance', v_closing_bal
        ),
        'month_summary', COALESCE(v_month_rows, '[]'::json),
        'expenses', COALESCE(v_expense_rows, '[]'::json),
        'summary', v_summary,
        'alerts', v_alerts
    );
END;
$$;


ALTER FUNCTION public.get_yearly_report(p_society_id bigint, p_year integer, p_year_type text) OWNER TO postgres;








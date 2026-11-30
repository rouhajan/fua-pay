SELECT jsonb_build_object(
    'payments', (SELECT jsonb_agg(jsonb_strip_nulls(to_jsonb(t)) ORDER BY id) FROM payments.payments t),
    'returns', (SELECT jsonb_agg(jsonb_strip_nulls(to_jsonb(t)) ORDER BY id) FROM payments.settlement_returns t),
    'attempts', (SELECT jsonb_agg(jsonb_strip_nulls(to_jsonb(t)) ORDER BY id) FROM payments.settlement_return_provider_attempts t),
    'recovery', (SELECT jsonb_agg(jsonb_strip_nulls(to_jsonb(t)) ORDER BY payment_id) FROM payments.csob_payment_reconciliation t),
    'accounts', (SELECT jsonb_agg(jsonb_strip_nulls(to_jsonb(t)) ORDER BY id) FROM credits.accounts t),
    'movements', (SELECT jsonb_agg(jsonb_strip_nulls(to_jsonb(t)) ORDER BY account_id, sequence) FROM credits.movements t),
    'holds', (SELECT jsonb_agg(jsonb_strip_nulls(to_jsonb(t)) ORDER BY settlement_return_id) FROM credits.return_holds t),
    'audit', (SELECT jsonb_agg(jsonb_strip_nulls(to_jsonb(t)) ORDER BY id) FROM audit.events t)
);

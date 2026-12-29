-- Retry binary movement samples normalized by the L2TB reader. JSON and
-- nonfinite values remain invalid and keep their existing retry schedule.
UPDATE gc.delivery_failures SET next_attempt_at = now()
WHERE stream = 'telemetry' AND filename LIKE '%.l2t'
  AND error_code IN (
      'decoder_rule_movement_high_large', 'decoder_rule_movement_high_within_unit', 'decoder_rule_movement_high_small',
      'decoder_rule_movement_low_large', 'decoder_rule_movement_low_within_unit', 'decoder_rule_movement_low_small'
  );

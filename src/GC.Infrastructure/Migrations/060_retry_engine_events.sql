-- Reschedule retained telemetry once after upgrading the engine-event decoder.
-- The same rejection can surface at either IL offset after JIT optimization.
UPDATE gc.delivery_failures SET next_attempt_at = now()
WHERE stream = 'telemetry' AND error_code IN (
    'decoder_InvalidDataException_Fail@A/ValidateRecord@1162/Validate@3F1/Decode@35D/Read@43',
    'decoder_InvalidDataException_Fail@A/ValidateRecord@A7C/Validate@3F1/Decode@35D/Read@43'
);

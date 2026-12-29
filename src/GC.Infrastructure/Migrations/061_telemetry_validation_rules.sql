-- Re-evaluate the remaining 1.1.6 failures with stable, privacy-safe rule codes.
UPDATE gc.delivery_failures SET next_attempt_at = now()
WHERE stream = 'telemetry'
  AND error_code = 'decoder_InvalidDataException_Fail@A/ValidateRecord@ADB/Validate@3F1/Decode@35D/Read@43';

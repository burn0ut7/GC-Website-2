-- Recheck retained spawn batches after installing the decoder that accepts absent prefab names.
UPDATE gc.delivery_failures SET next_attempt_at=now()
WHERE stream='telemetry' AND error_code='decoder_InvalidDataException_Fail@A/Text@31/ValidateRecord@97A/Validate@3F1/Decode@35D';

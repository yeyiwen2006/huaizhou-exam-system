-- The installation ACK already binds exam, participant, device, entry and paper version.
-- Keep the student's later review on that same durable record.
ALTER TABLE exam.command_events ADD COLUMN paper_reviewed_at timestamptz;

UPDATE exam.command_events e SET paper_reviewed_at = reviewed.recorded_at
FROM exam.version_events reviewed
WHERE reviewed.operation_type = 'paper.confirm-review' AND reviewed.exam_id = e.exam_id
  AND e.event_type = 'PaperUpdated' AND e.acknowledgement_result = 'Applied'
  AND e.participation_id = reviewed.payload->>'participantId'
  AND e.target_device_id = reviewed.payload->>'deviceId'
  AND e.entry_version::text = reviewed.payload->>'entryVersion'
  AND e.target_authorization_version::text = reviewed.payload->>'authorizationVersion'
  AND e.acknowledgement_paper_version::text = reviewed.payload->>'paperVersion'
  AND e.resource_version = e.acknowledgement_paper_version;

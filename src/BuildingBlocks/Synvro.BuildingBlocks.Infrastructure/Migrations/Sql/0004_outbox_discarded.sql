-- FR-OPS-004 (G-44): an operator can give up a dead-lettered event for good. The row stays as evidence, its content is emptied, and it is not dispatched again.
ALTER TABLE core.outbox_messages DROP CONSTRAINT outbox_messages_state_check;
ALTER TABLE core.outbox_messages ADD CONSTRAINT outbox_messages_state_check CHECK (state IN ('Pending', 'Dispatched', 'DeadLettered', 'Discarded'));

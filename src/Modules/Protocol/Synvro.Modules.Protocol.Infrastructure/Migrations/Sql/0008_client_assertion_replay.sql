-- Module 007, FR-APP-002: consumed_tokens now records the jti of each client assertion until it expires; expired rows of an organization are removed as new ones arrive.

GRANT DELETE ON protocol.consumed_tokens TO synvro_app;

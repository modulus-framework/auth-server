-- FR-FND-009 (gap G-39): a consumer's record that it handled an event stays, so a host's login cannot make the event be handled again by forgetting it. Nothing in the product deleted one.
REVOKE DELETE ON core.consumed_events FROM synvro_app, synvro_platform;

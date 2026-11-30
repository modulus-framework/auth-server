-- FR-FND-009 (gap G-39): the hosts delete no protocol client or scope; only the erasing role does. Nothing in the product did.
REVOKE DELETE ON protocol.oidc_applications, protocol.oidc_scopes FROM synvro_app, synvro_platform;

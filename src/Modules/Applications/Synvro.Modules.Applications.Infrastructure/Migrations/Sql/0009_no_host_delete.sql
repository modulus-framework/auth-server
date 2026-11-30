-- FR-FND-009 (gap G-39): the hosts delete no application or client credential; only the erasing role does. Nothing in the product did.
REVOKE DELETE ON apps.applications, apps.application_credentials FROM synvro_app, synvro_platform;

-- FR-FND-009 (gap G-39): the hosts delete no account, e-mail address or password credential; only the erasing role does. Nothing in the product did.
REVOKE DELETE ON users.users, users.user_emails, users.password_credentials FROM synvro_app, synvro_platform;

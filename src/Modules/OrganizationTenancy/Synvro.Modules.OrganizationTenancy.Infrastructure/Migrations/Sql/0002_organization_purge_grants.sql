-- AS-RLM-07: the hard-delete job (synvro_platform inside PlatformScope) removes the organization row and its domains after writing the tombstone.
GRANT DELETE ON organizations.organizations TO synvro_platform;
GRANT DELETE ON organizations.provisioning_runs TO synvro_platform;

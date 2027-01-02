-- Module 008, FR-OID-005 and FR-APP-004: an application may shorten the lifetimes of its tokens. Forward-only (expand). Null (every existing application): the organization's.

ALTER TABLE apps.applications
  ADD COLUMN access_token_minutes  integer NULL CHECK (access_token_minutes BETWEEN 1 AND 10),
  ADD COLUMN id_token_minutes      integer NULL CHECK (id_token_minutes BETWEEN 1 AND 10),
  ADD COLUMN refresh_token_minutes integer NULL CHECK (refresh_token_minutes BETWEEN 60 AND 43200);

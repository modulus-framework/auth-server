# Quickstart: Authorization: RBAC and basic ABAC

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Create role `orders-clerk` with `orders.read`; assign to a user; decode the token claims
2. Publish a same-department ABAC policy; evaluate with matching and non-matching departments
3. Roll back; behaviour reverts

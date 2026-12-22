#!/usr/bin/env python3
"""Shared by the Compose checks: how a person gets an admin token. There is no bootstrap client; the first owner signs in through the platform's admin sign-in client
(`synvro-admin-console`, authorization code with PKCE) and sets up the authenticator that a platform administrator needs.

As a command, `python3 compose_owner.py <base-url>` signs the first owner in (first sign-in only, because it enrols) and prints the access token. Standard library only.
"""
import base64, hashlib, hmac, html, json, re, secrets, ssl, struct, sys, time, urllib.error, urllib.parse, urllib.request

HOST = "platform.auth.localhost"
OWNER, OWNER_PASSWORD = "owner@example.com", "correct-horse-battery"
CLIENT = "synvro-admin-console"
# The stack must be started with ADMIN_SIGN_IN_REDIRECT_URI set to this. Nothing listens there: the checks read the code from the redirect.
CALLBACK = "http://127.0.0.1:9/cb"


class Failed(Exception):
    pass


def check(condition, message):
    if not condition:
        raise Failed(message)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *arguments, **options):
        return None


OPENER = urllib.request.build_opener(NoRedirect)


class Browser:
    """One cookie jar, no automatic redirects. The stack is plain HTTP here, so the Secure cookies are passed by hand."""

    def __init__(self, base):
        self.base, self.cookies = base, {}

    def request(self, path, form=None, body=None, headers=None, method=None):
        headers = {"Host": HOST, **(headers or {})}
        if self.cookies:
            headers["Cookie"] = "; ".join(f"{k}={v}" for k, v in self.cookies.items())
        data = None
        if form is not None:
            data = urllib.parse.urlencode(form).encode()
        elif body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        # The proxy answers its own 503 page ("No server is available") while its health check has not yet
        # (or briefly no longer) marked the web host up. That request never reached the application, so
        # repeating it is safe, even a POST. Any other answer, a 503 from the application included, is returned.
        for attempt in range(30):
            try:
                response = OPENER.open(urllib.request.Request(self.base + path, data=data, headers=headers, method=method), timeout=20)
            except urllib.error.HTTPError as error:
                response = error
            except urllib.error.URLError as error:
                # A connection that failed in the TLS handshake or was refused carried no request, so repeating it is safe, even a POST
                # (a proxy that has just started, or reloads, closes such connections; seen once in CI as SSLEOFError).
                if not isinstance(error.reason, (ssl.SSLEOFError, ConnectionRefusedError)) or attempt == 29:
                    raise
                time.sleep(2)
                continue
            if response.status != 503:
                break
            content = response.read().decode(errors="replace")
            if "No server is available to handle this request" not in content:
                return response.status, response.headers, content
            time.sleep(2)
        else:
            return response.status, response.headers, content
        for header in response.headers.get_all("Set-Cookie") or []:
            name, _, value = header.split(";")[0].partition("=")
            if value and "01 Jan 1970" not in header:
                self.cookies[name] = value
            else:
                self.cookies.pop(name, None)
        return response.status, response.headers, response.read().decode()


def field(page, name):
    match = re.search(f'name="{name}" value="([^"]*)"', page)
    check(match, f"the page has no field {name}: {page[-600:]}")
    return html.unescape(match.group(1))


def totp(key, offset=0):
    secret = base64.b32decode(key + "=" * (-len(key) % 8))
    digest = hmac.new(secret, struct.pack(">Q", int(time.time()) // 30 + offset), hashlib.sha1).digest()
    start = digest[-1] & 0x0F
    return f"{(struct.unpack('>I', digest[start:start + 4])[0] & 0x7FFFFFFF) % 1_000_000:06d}"


def start_sign_in(base, username, password, client=CLIENT):
    """Authorization code with PKCE up to the answer to the password."""
    browser = Browser(base)
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    query = urllib.parse.urlencode({"response_type": "code", "client_id": client, "redirect_uri": CALLBACK, "scope": "openid admin", "state": "s1", "code_challenge": challenge, "code_challenge_method": "S256"})
    status, headers, page = browser.request("/connect/authorize?" + query)
    check(status in (302, 303) and "auth/login" in headers.get("Location", ""), f"authorize must redirect to the login page, got {status} {page}")
    location = urllib.parse.urlparse(headers["Location"])
    _, _, page = browser.request(location.path + "?" + location.query)
    return_url = field(page, "return_url")
    status, _, answer = browser.request("/auth/login", {"username": username, "password": password, "return_url": return_url, "csrf": field(page, "csrf")})
    return browser, verifier, return_url, status, answer


def exchange(browser, verifier, return_url, client=CLIENT):
    status, headers, page = browser.request(return_url)
    location = headers.get("Location", "")
    check(location.startswith(CALLBACK) and "code=" in location, f"authorize after sign-in must return a code, got {status} {location}")
    code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query)["code"][0]
    status, _, body = Browser(browser.base).request("/connect/token", {"grant_type": "authorization_code", "client_id": client, "code": code, "code_verifier": verifier, "redirect_uri": CALLBACK})
    check(status == 200, f"token exchange answered {status}: {body}")
    return json.loads(body)["access_token"]


def sign_in_owner(base):
    """The first person is a platform administrator, so the password alone does not sign them in: they must set up an authenticator first (AS-PLT-06). Returns an access token
    that passes step-up for 300 seconds."""
    owner, verifier, return_url, status, page = start_sign_in(base, OWNER, OWNER_PASSWORD)
    match = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and match and "__Host-synvro_session" not in owner.cookies, f"the owner must be made to enrol before getting a session ({status}): {page[-600:]}")
    status, _, answer = owner.request("/auth/login/enroll", {"code": totp(match.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
    check(status == 200 and "__Host-synvro_session" in owner.cookies, f"enrolment at sign-in answered {status}: {answer[-600:]}")
    return exchange(owner, verifier, return_url)


if __name__ == "__main__":
    try:
        print(sign_in_owner(sys.argv[1]))
    except Failed as failure:
        print("FAIL:", failure, file=sys.stderr)
        sys.exit(1)

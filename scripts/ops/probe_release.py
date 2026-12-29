"""Read-only, credential-free first-start probes. Run on the deployment network."""
import argparse
import json
import sys
import urllib.error
import urllib.parse
import urllib.request

MAX_BODY = 1024 * 1024


class ProbeError(Exception):
    pass


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def origin(value, schemes):
    try:
        parsed = urllib.parse.urlsplit(value)
        port = parsed.port
    except ValueError:
        raise ProbeError("Invalid origin.") from None
    if (parsed.scheme not in schemes or not parsed.hostname or parsed.username is not None
            or parsed.password is not None or parsed.path not in ("", "/")
            or parsed.query or parsed.fragment or any(c.isspace() for c in value)):
        raise ProbeError("Use an origin only, without credentials, path, query or fragment.")
    return value.rstrip("/")


def read(url):
    # No redirect following, proxy environment, cookie jar or TLS bypass.
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())
    try:
        try:
            response = opener.open(urllib.request.Request(url, headers={"Accept": "*/*"}), timeout=10)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            body = response.read(MAX_BODY + 1)
            if len(body) > MAX_BODY:
                raise ProbeError("Response exceeds probe limit.")
            return response.status, response.headers.get_content_type(), body
    except (OSError, ValueError):
        raise ProbeError("Connection or TLS validation failed.") from None


def require(condition, message):
    if not condition:
        raise ProbeError(message)


def json_response(response):
    status, mime, body = response
    require(status == 200 and mime == "application/json", "Expected HTTP 200 JSON from backend, not SPA.")
    try:
        value = json.loads(body)
    except (ValueError, UnicodeError):
        raise ProbeError("Invalid JSON response.") from None
    require(isinstance(value, dict), "Expected JSON object.")
    return value


def probe(public, backend, product, domain, bff=False, fetch=read):
    def check(label, action):
        try:
            action()
        except ProbeError as error:
            raise ProbeError(f"{label}: {error}") from None
        print(f"PASS {label}")

    def health(path):
        status, _, body = fetch(backend + path)
        require(status == 200 and body == b"Healthy", "Expected internal HTTP 200 Healthy.")

    def product_config():
        data = json_response(fetch(public + "/api/public/product"))
        require(data.get("key") == product and data.get("workspaceBaseDomain") == domain,
                "Unexpected product key or workspace domain.")

    def discovery():
        metadata = json_response(fetch(public + "/.well-known/openid-configuration"))
        for key, value in {
            "issuer": public + "/",
            "token_endpoint": public + "/api/system/Auth/login",
            "jwks_uri": public + "/.well-known/jwks",
        }.items():
            require(metadata.get(key) == value, f"Unexpected OIDC {key}; check host, HTTPS and proxy trust.")

    def jwks():
        keys = json_response(fetch(public + "/.well-known/jwks")).get("keys")
        require(isinstance(keys, list) and bool(keys) and all(isinstance(k, dict) for k in keys),
                "Missing public keys.")
        require(any(k.get("kty") == "RSA" and k.get("n") and k.get("e") for k in keys),
                "No RSA public key.")
        require(not any(set(k) & {"d", "p", "q", "dp", "dq", "qi", "oth", "k"} for k in keys),
                "Unexpected non-public key material.")

    def anonymous_session():
        status, mime, _ = fetch(public + "/bff/session")
        require(status == 401 and mime != "text/html", "Expected anonymous HTTP 401, not SPA or redirect.")

    check("internal liveness", lambda: health("/health/live"))
    check("internal readiness", lambda: health("/health/ready"))
    check("public product", product_config)
    check("public OIDC discovery", discovery)
    check("public JWKS", jwks)
    if bff:
        check("anonymous BFF session", anonymous_session)
    else:
        print("NOT RUN anonymous BFF session (enable --bff when configured)")
    print("Probe passed. Browser authentication, tenant isolation, image digest and restore remain separate checks.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--public", required=True, help="HTTPS public site origin")
    parser.add_argument("--backend", required=True, help="Internal Web origin reachable from this machine")
    parser.add_argument("--product", required=True, help="Expected Product__Key")
    parser.add_argument("--workspace-domain", required=True, help="Expected Tenant__WorkspaceBaseDomain")
    parser.add_argument("--bff", action="store_true", help="Require anonymous BFF session rejection")
    args = parser.parse_args()
    try:
        probe(origin(args.public, ("https",)), origin(args.backend, ("http", "https")),
              args.product, args.workspace_domain, args.bff)
    except ProbeError as error:
        print(f"FAIL {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())

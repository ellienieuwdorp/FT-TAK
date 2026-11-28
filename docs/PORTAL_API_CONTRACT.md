# PORTAL API CONTRACT — OTS v1.8.3 → FT-TAK

Exact response contracts for the OpenTAK Onboarding Portal-facing API surface,
extracted from OpenTAKServer v1.8.3 source + Flask-Security-Too 5.8.3 by a
multi-agent audit (2026-11-27). FT-TAK must emit these shapes byte-identically
(key SET and value semantics; key order irrelevant).

Deliberate divergences from OTS (documented, not bugs):
- FT-TAK does NOT replicate OTS's `bleach.clean()` mutation of passwords on
  `/api/user/add` (stores the password the user typed).
- Auth tokens are opaque to clients; FT-TAK uses its own token format with
  identical placement semantics (`auth_token` query param and
  `Authentication-Token` header).


---

## Group: login-session

_Flask-Security auth endpoints (/api/login GET+POST), generic 401/403 bodies, auth-token mechanics — OpenTAKServer v1.8.3 + Flask-Security-Too 5.8.3_


### `POST /api/login`

**Auth:** Anonymous endpoint. Registered by Flask-Security's blueprint: url_prefix = SECURITY_URL_PREFIX = '/api' (/Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/defaultconfig.py:214) + LOGIN_URL default '/login' (/tmp/fst/flask_security/core.py:183); route added with methods=['GET','POST'], endpoint 'security.login' (/tmp/fst/flask_security/views.py:1190-1222). Decorator chain: @unauth_csrf() only (/tmp/fst/flask_security/views.py:164) — a no-op here because WTF_CSRF_ENABLED=False (defaultconfig.py:209; decorators.py:190-245 handle_csrf returns None when WTF_CSRF_ENABLED false). NO CSRF token is ever required on any OTS request. If the caller is ALREADY authenticated (session cookie, or a valid Authentication-Token header / auth_token query param — Flask-Login invokes _request_loader even on login), the request short-circuits to handle_already_auth (/tmp/fst/flask_security/views.py:169-172, /tmp/fst/flask_security/utils.py:1522-1549): POST+JSON → 400 (see errors).


**Request:** Body is read as JSON only when Content-Type is application/json (request.is_json) and Content-Length > 0; otherwise form-encoded body is used (/tmp/fst/flask_security/forms.py:1088-1094 build_form_from_request). Fields (LoginForm, /tmp/fst/flask_security/forms.py:503-630, modified by build_login_form forms.py:638-655 because SECURITY_USERNAME_ENABLE=True, defaultconfig.py:205):
- username: string. Validator chain: username_validator (forms.py:230-235) → UsernameUtil.validate (/tmp/fst/flask_security/username_util.py:77-107): (1) empty → treated as not provided (returns None,None); (2) bleach.clean(username.strip(), strip=True) — if the cleaned value differs from the input → error 'Username contains illegal characters' (USERNAME_ILLEGAL_CHARACTERS, core.py:584-587). bleach does NOT mutate stored data here — on LOGIN it only rejects; (3) OTS override check_username (/Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/UsernameValidator.py:15-26): every char must be Unicode category L* or N*, or '_' or '.'; otherwise message overridden by OTS: 'Username can contain only letters, numbers, underscores, and periods' (defaultconfig.py:235-238); (4) unicodedata.normalize('NFKD', ...) — field.data is REPLACED by the normalized value before user lookup (forms.py:231-233); (5) length must be 1..32 (SECURITY_USERNAME_MIN_LENGTH=1 defaultconfig.py:234; USERNAME_MAX_LENGTH default 32 core.py:374). Lookup is case-insensitive (core.py:1767-1779).
- email: string, OPTIONAL (because USERNAME_ENABLE replaces the field with validators [Optional(), EmailValidation(verify=False)], forms.py:646-655). If non-empty it takes PRECEDENCE over username for identity resolution (forms.py:567-585); syntactically invalid email → 'Invalid email address' error (core.py:498). Email lookup case-insensitive (core.py:315-317).
- password: string, REQUIRED (password_required, forms.py:185,333-336); missing/empty → 'Password not provided' (core.py:500). Normalized via password_util.normalize (NFKD) before verification (forms.py:610).
- remember: boolean, optional, default False (DEFAULT_REMEMBER_ME, core.py:301). true → sets flask_login remember_token cookie (SameSite=Strict per REMEMBER_COOKIE_SAMESITE, defaultconfig.py:203).
- next: string, optional (hidden field; only affects non-JSON redirects).
Query params: include_auth_token — PRESENCE-only check ('include_auth_token' in request.args; any value incl. empty) controls whether the auth token is returned (/tmp/fst/flask_security/utils.py:1247-1262; BACKWARDS_COMPAT_AUTH_TOKEN default False core.py:370); next — redirect propagation (JSON clients unaffected).
Response format selection (_want_json): request.is_json OR Accept best-match == application/json (/tmp/fst/flask_security/utils.py:1282-1298).


**Success:** 200, Content-Type: application/json (forced by default_render_json, /tmp/fst/flask_security/views.py:151-159 — every Flask-Security JSON response is wrapped {"meta":{"code":<status>},"response":{...}}). Flow: form.validate_on_submit() → tf_enter (returns None for users without 2FA setup since SECURITY_TWO_FACTOR_REQUIRED defaults False and OTS users get no tf_primary_method; tf_plugin.py:191-249) → login_user → base_render_json(form, include_auth_token=True, additional=dict(tf_required=False)) (views.py:179-197; utils.py:1221-1270).
response keys:
- user: object = user.get_security_payload() which is {} EMPTY by default (core.py:1014-1019) — OTS does NOT override it (/Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/models/user.py has serialize()/to_json() but no get_security_payload). SECURITY_USER_IDENTITY_ATTRIBUTES does NOT add keys here.
- user.authentication_token: string — ONLY present when ?include_auth_token was in the query string (utils.py:1247-1262).
- csrf_token: string (flask_wtf generate_csrf; utils.py:1266) — opaque, never validated by OTS (WTF_CSRF_ENABLED=False).
- tf_required: false (boolean; views.py:196).
WITH ?include_auth_token:
{"meta":{"code":200},"response":{"csrf_token":"IjgwNmZhNmU0YTk4ZDk0OWFkMzVlNGFhNDE2NDE4ZDQ3YjU4MzM0ZDki.aN2nXg.lYx0PqkDgCbt9HDQ9QyNPtGM2Fk","tf_required":false,"user":{"authentication_token":"eyJ2ZXIiOiAiNSIsICJ1aWQiOiAiYzRjOTRlOTk0ZGQ0NGM4ZTk0ZDM0NWJjNzA5NzE1ZmEiLCAiZnNfcGFhIjogMTc2NDIzNDU2Ny44OTEsICJleHAiOiAwfQ.aN2nXg.p7wW4T2RkY9oVxFhG3cQ1mN8sLo"}}}
WITHOUT include_auth_token:
{"meta":{"code":200},"response":{"csrf_token":"IjgwNmZhNmU0YTk4ZDk0OWFkMzVlNGFhNDE2NDE4ZDQ3YjU4MzM0ZDki.aN2nXg.lYx0PqkDgCbt9HDQ9QyNPtGM2Fk","tf_required":false,"user":{}}}
Response headers: Content-Type: application/json; Set-Cookie: session=<flask session> (session now holds _user_id=fs_uniquifier, fs_paa, fs_cc='set', csrf_token); Set-Cookie: XSRF-TOKEN=<generate_csrf()>; Path=/; SameSite=Strict (not HttpOnly, not Secure) — emitted by csrf_cookie_handler because login_user set session['fs_cc']='set' (utils.py:242, 1145-1210; cookie name defaultconfig.py:208, attrs core.py:363-367); Set-Cookie: remember_token=... only if remember true; Cache-Control: no-store, private (security blueprint after_request add_cache_control, core.py:1822-1823, utils.py:1213-1218).


**Errors:** ALL error bodies use the same envelope; on form errors the response contains ONLY field_errors/errors (NO csrf_token, NO identity_attributes — 'additional' is applied only on the success branch, utils.py:1234-1270).
1) Wrong credentials / unknown username / missing password / malformed email / disallowed username chars — ANY error on the email, password, or username field is squashed by SECURITY_RETURN_GENERIC_RESPONSES=True (defaultconfig.py:213): field errors are cleared and one generic message per failing field is appended to form-level errors (views.py:200-208, forms.py:294-315), serialized by json_error_response (utils.py:1301-1340; the WTForms form-level key None becomes ""):
400 {"meta":{"code":400},"response":{"field_errors":{"":["Authentication failed - identity or password/passcode invalid"]},"errors":["Authentication failed - identity or password/passcode invalid"]}} (message GENERIC_AUTHN_FAILED, core.py:403-406). If TWO squashed fields failed (e.g. bad email format AND missing password) the identical string appears twice in both arrays.
2) password provided but NO username and NO email: LoginForm.validate leaves ifield unset → USER_DOES_NOT_EXIST goes to form-level errors and is NOT squashed (forms.py:594-603; core.py:512):
400 {"meta":{"code":400},"response":{"field_errors":{"":["Specified user does not exist"]},"errors":["Specified user does not exist"]}}
3) Disabled account (correct password, active=False): DISABLED_ACCOUNT lands on the identity field → squashed → identical generic 400 as (1) (forms.py:620-624).
4) Already authenticated (valid session cookie OR valid auth token sent with the login POST): 400 {"meta":{"code":400},"response":{"errors":["You can only access this endpoint when not logged in."]}} — note NO field_errors key and NO csrf_token (utils.py:1540-1544; ANONYMOUS_USER_REQUIRED core.py:539-542).
5) User WITH 2FA configured: 200 {"meta":{"code":200},"response":{"csrf_token":"...","tf_required":true,"tf_method":...,...}} per tf_plugin.py:191-249 — not reachable for OTS-provisioned users (no 2FA setup flow is forced; TWO_FACTOR_ALWAYS_VALIDATE=False defaultconfig.py:228).


**Side effects:** On success: SECURITY_TRACKABLE=True (defaultconfig.py:207) mutates the user row (utils.py:225-240): last_login_at = previous current_login_at (or now on first login); current_login_at = now (naive UTC); last_login_ip = previous current_login_ip; current_login_ip = request.remote_addr; login_count += 1 (starts at 1). Committed via after_this_request(view_commit) (views.py:190). These values surface later in User.serialize() (models/user.py:33-49). Session cookie established (session-based auth now works for subsequent requests); session['fs_paa']=now, session['fs_cc']='set' → XSRF-TOKEN cookie on this response. Token generation is STATELESS — nothing stored; every call returns a different token (fs_paa timestamp) and ALL issued tokens stay valid until the user's fs_uniquifier changes (password change/user re-creation). Failed logins with an existing user call user.track_failed_authn (no-op without extra columns) and perform a dummy hash_password for timing equalization (forms.py:601-613).


### `GET /api/login`

**Auth:** Anonymous OR authenticated; same route/decorators as POST (views.py:164-166, 1190-1222). JSON shape returned only when the client sends Accept: application/json (or a JSON Content-Type) — _want_json (utils.py:1282-1298); otherwise HTML template.


**Request:** No params read for the JSON path (query param 'next' stored into the hidden form field only). This is the call the portal's dormant get_csrf_token uses: it parses body.response.csrf_token.


**Success:** 200, Content-Type: application/json.
UNAUTHENTICATED caller (views.py:210-218; utils.py:1221-1270): {"meta":{"code":200},"response":{"csrf_token":"IjgwNmZhNmU0YTk4ZDk0OWFkMzVlNGFhNDE2NDE4ZDQ3YjU4MzM0ZDki.aN2nXg.lYx0PqkDgCbt9HDQ9QyNPtGM2Fk","identity_attributes":["email","username"]}}
- identity_attributes: list of strings = keys of SECURITY_USER_IDENTITY_ATTRIBUTES; default is ['email'] (core.py:315-317) and because SECURITY_USERNAME_ENABLE=True 'username' is appended at the END (core.py:1757-1779; utils.py:1045-1052) → exactly ["email","username"].
AUTHENTICATED caller (session cookie or token; handle_already_auth GET branch, views.py:169-172, utils.py:1522-1549): {"meta":{"code":200},"response":{"user":{},"csrf_token":"<opaque>","identity_attributes":["email","username"]}} — user is the EMPTY object (get_security_payload default {}, core.py:1014-1019; include_auth_token is False on this path so no authentication_token ever).
Headers: unauthenticated GET sets session['fs_cc']='set' (views.py:211-213) → Set-Cookie: XSRF-TOKEN=<generate_csrf()>; Path=/; SameSite=Strict plus a Set-Cookie: session=... ; Cache-Control: no-store, private (core.py:1822-1823).


**Errors:** None for JSON GET — always 200 (form not validated on GET).


**Side effects:** Creates/updates a Flask session (fs_cc, csrf_token raw value) so the XSRF-TOKEN cookie is emitted. No DB writes.


### `ANY <any @auth_required endpoint> — generic 401 contract`

**Auth:** OTS API endpoints use @auth_required() with no args (e.g. /Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/blueprints/ots_api/api.py:214,284,390...). With no args the mechanisms tried are {'session','token'} in fixed order token→session; 'basic' excluded so NO WWW-Authenticate header is ever set (decorators.py:301-425, esp. 391-403). Token check = _check_token → login_manager.request_callback = _request_loader (core.py:716-749, decorators.py:138-148); session check = _check_session requires Flask-Login session cookie auth (decorators.py:151-170).


**Request:** Credentials accepted, first match wins: (1) JSON body key 'auth_token' (only when Content-Type is JSON) — HIGHEST precedence; (2) query param 'auth_token'; (3) header 'Authentication-Token' — token = request.args.get('auth_token', header) then overridden by json body (core.py:725-732; config names: TOKEN_AUTHENTICATION_KEY='auth_token' core.py:292, TOKEN_AUTHENTICATION_HEADER='Authentication-Token' core.py:293; OTS overrides neither). Or a valid Flask session cookie. Note: a request carrying an INVALID token but a VALID session cookie still succeeds via the session mechanism (token failure just returns None and the next mechanism is tried).


**Success:** n/a — on success the wrapped view runs; request-global fs_authn_via is set to 'token' or 'session' (decorators.py:418-419).


**Errors:** Missing/invalid/expired token AND no session → security._unauthn_handler = default_unauthn_handler (core.py:1485, decorators.py:52-85): if client wants JSON (Accept: application/json or JSON Content-Type):
HTTP 401, Content-Type: application/json, body EXACTLY:
{"meta":{"code":401},"response":{"errors":["You must sign in to view this resource."]}}
(message UNAUTHENTICATED, core.py:419-422; wrapped by default_render_json views.py:151-159; json_error_response puts only the 'errors' key — no 'field_errors', no 'csrf_token'; utils.py:1301-1340). Headers dict is empty (no WWW-Authenticate since basic not enabled). If the client does NOT want JSON: 302 redirect to /api/login?next=<original-url-relativized> (decorators.py:77-85). No Cache-Control forcing here (that after_request hook is only on the security blueprint).


**Side effects:** Sends the user_unauthenticated signal (decorators.py:62-65). None visible to clients.


### `ANY <any roles_required/roles_accepted endpoint> — generic 403 contract`

**Auth:** OTS admin endpoints chain e.g. @auth_required() + @roles_required('administrator') or @roles_accepted(...). roles_required: ALL roles needed; roles_accepted: ANY (decorators.py:484-540). Role possession evaluated via flask_principal RoleNeed populated from current_user.roles at identity load (core.py:758-768).


**Request:** Same authentication inputs as the 401 contract; role names are matched against Role.name strings.


**Success:** n/a — wrapped view runs when role check passes.


**Errors:** Authenticated but lacking the role → security._unauthz_handler = default_unauthz_handler (core.py:1489-1490, decorators.py:121-133): if client wants JSON:
HTTP 403, Content-Type: application/json, body EXACTLY:
{"meta":{"code":403},"response":{"errors":["You do not have permission to view this resource."]}}
(message UNAUTHORIZED, core.py:418; only key under response is 'errors'). Non-JSON clients: UNAUTHORIZED_VIEW default None (core.py:211) → plain Flask abort(403) HTML page. GOTCHA: if an endpoint has ONLY @roles_required (no @auth_required) an unauthenticated JSON request also yields this 403 (Permission.can() is False with the anonymous identity), NOT a 401 — decorator ORDER on each endpoint determines whether anonymous callers see 401 or 403.


**Side effects:** None.


### Shared shapes (login-session)

UNIVERSAL ENVELOPE — every Flask-Security JSON response (success and error, all statuses) is produced by default_render_json (/tmp/fst/flask_security/views.py:151-159): make_response(jsonify({\"meta\": {\"code\": <int HTTP status>}, \"response\": <payload>}), status, {\"Content-Type\": \"application/json\"}). OTS does not override render_json (Security(...) is instantiated with only mail_util_cls/password_util_cls/username_util_cls — /Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/app.py:221-228, 362-369).

ERROR PAYLOAD SHAPE — json_error_response (/tmp/fst/flask_security/utils.py:1301-1340): response contains \"errors\": [<string>...] ALWAYS (flat list; built from the passed string plus every field error), and \"field_errors\": {<fieldName or \"\" for form-level>: [<string>...]} ONLY when field errors exist (the WTForms form-level None key is renamed to \"\"). Unauthn/unauthz/already-auth bodies therefore have ONLY \"errors\"; failed-login bodies have BOTH.

response.user PAYLOAD — UserMixin.get_security_payload returns {} (literally empty object; /tmp/fst/flask_security/core.py:1014-1019). OTS never overrides it, so across login/verify the user object contains at most ONE key: \"authentication_token\" (added only when ?include_auth_token present; utils.py:1247-1262). The portal/clients must NOT expect id/username/email inside response.user. (OTS's own /api/me etc. use User.serialize()/to_json() — different endpoints, out of this group's scope; models/user.py:33-54.)

csrf_token VALUE — flask_wtf.csrf.generate_csrf(): itsdangerous URLSafeTimedSerializer(SECRET_KEY, salt='wtf-csrf-token').dumps(<40-hex random stored in session['csrf_token']>). With OTS's WTF_CSRF_ENABLED=False (defaultconfig.py:209) and WTF_CSRF_CHECK_DEFAULT=False (defaultconfig.py:212) this token is NEVER validated server-side on any mechanism in practice — a C# implementation may return any opaque non-empty string; it must merely be present at response.csrf_token and in the XSRF-TOKEN cookie.

AUTHENTICATION TOKEN — generation (core.py:922-964): tdata = {\"ver\":\"5\", \"uid\": str(user.fs_uniquifier), \"fs_paa\": <float unix time>, \"exp\": 0}. OTS's User (fsqla_v3 FsUserMixin) has NO fs_token_uniquifier column (only fs_uniquifier, models/fsqla.py:103; nothing added in opentakserver/models/user.py), so uid = fs_uniquifier (a uuid4 hex). exp = int(TOKEN_EXPIRE_TIMESTAMP(user)) = 0 → no embedded expiry. Serialized+signed by security.remember_token_serializer = itsdangerous.URLSafeTimedSerializer(secret_keys=[app SECRET_KEY], salt='remember-salt') (core.py:826-835, 1724; REMEMBER_SALT core.py:300; SECRET_KEY = env or random hex, defaultconfig.py:9). Resulting string: base64url(JSON payload)[.optional zlib] + '.' + base64url(timestamp) + '.' + base64url(HMAC-SHA1 sig). VERIFICATION per request (_request_loader core.py:716-749 + parse_auth_token utils.py:557-592): loads() with max_age = TOKEN_MAX_AGE = None (core.py:294) → signature-only check, no age limit; dict payload must contain keys ver/uid/exp; exp>0 would be compared to now (here always 0 = never); legacy list payloads (ver 3/4) also accepted; then datastore.find_user(fs_uniquifier=uid), require user.active, user.verify_auth_token(tdata) default True (core.py:975-989). TOKEN IS FULLY OPAQUE TO CLIENTS — never parsed client-side; a C# implementation may use its OWN signed format provided: (a) it is a URL-safe string, (b) it is accepted from JSON body key 'auth_token' > query param 'auth_token' > header 'Authentication-Token' (that precedence, core.py:725-732), (c) all tokens for a user are invalidated together when the user's uniquifier rotates (Flask-Security rotates fs_uniquifier on password change → sessions AND tokens die), and (d) tokens otherwise never expire under OTS config.

SESSION AUTH — _user_loader (core.py:701-713): Flask session cookie stores fs_uniquifier (Flask-Login alternative id); lookup by fs_uniquifier, require active. fs_authn_via request-global distinguishes 'session' vs 'token'.

CONTENT NEGOTIATION (_want_json, utils.py:1282-1298) — JSON responses are returned iff request.is_json (Content-Type application/json or */*+json) OR Accept header's best match is application/json. Clients that omit both get 302 redirects (unauthn) / HTML (login GET, 403).

COOKIES/HEADERS SUMMARY — XSRF-TOKEN cookie (name defaultconfig.py:208) set on: login GET (JSON), successful login POST, with attrs samesite=Strict, httponly=False, secure=False, path=/ (CSRF_COOKIE core.py:363-367; handler utils.py:1145-1210); cleared on logout (session fs_cc='clear', utils.py:286-288). All /api/<security> blueprint responses carry Cache-Control: no-store, private (core.py:1822-1823, CACHE_CONTROL core.py:359, add_cache_control utils.py:1213-1218). Flask session cookie SameSite=strict (defaultconfig.py:204).

MESSAGE CATALOG USED BY THIS GROUP (exact strings, core.py): GENERIC_AUTHN_FAILED 'Authentication failed - identity or password/passcode invalid' (403-406); UNAUTHENTICATED 'You must sign in to view this resource.' (419-422); UNAUTHORIZED 'You do not have permission to view this resource.' (418); ANONYMOUS_USER_REQUIRED 'You can only access this endpoint when not logged in.' (539-542); USER_DOES_NOT_EXIST 'Specified user does not exist' (512); PASSWORD_NOT_PROVIDED 'Password not provided' (500); INVALID_EMAIL_ADDRESS 'Invalid email address' (498); USERNAME_ILLEGAL_CHARACTERS 'Username contains illegal characters' (584-587); USERNAME_DISALLOWED_CHARACTERS overridden by OTS to 'Username can contain only letters, numbers, underscores, and periods' (defaultconfig.py:235-238). All are English defaults; flask-babel could localize but OTS serves the default locale unless the client sends Accept-Language with a translated locale.


### Audit pass (CORRECTIONS — these OVERRIDE the text above where they conflict)

The contract is substantially correct — all JSON key sets, status codes, param names, message strings, token mechanics, precedence rules, squashing behavior, and the 401/403 bodies were re-verified against the source and match. Four corrections, one of them significant:

1. MAJOR — The XSRF-TOKEN cookie is NEVER emitted by OpenTAKServer. The contract claims Set-Cookie: XSRF-TOKEN is sent on login GET (JSON), successful login POST, and cleared on logout. In reality, csrf_cookie_handler is only registered inside Security._csrf_init (app.after_request(csrf_cookie_handler), /tmp/fst/flask_security/core.py:1984), and _csrf_init returns immediately at its first line when WTF_CSRF_ENABLED is falsy: `if not app.config.get("WTF_CSRF_ENABLED", True): return` (/tmp/fst/flask_security/core.py:1928-1929). OTS sets WTF_CSRF_ENABLED = False (/Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/defaultconfig.py:209), so the handler is never registered and SECURITY_CSRF_COOKIE_NAME = "XSRF-TOKEN" (defaultconfig.py:208) is dead config. (The same early return also skips the `CSRF_COOKIE_NAME and not csrf → raise ValueError` check at core.py:1970-1975, which is why OTS boots without CSRFProtect; the main app in opentakserver/app.py never initializes flask_wtf.CSRFProtect — only the separate eud_handler app does, and the early return applies there too.) Corrections to apply: (a) POST /api/login success headers: NO Set-Cookie: XSRF-TOKEN; only the flask session cookie (plus remember_token if requested). (b) GET /api/login: NO XSRF-TOKEN cookie; session["fs_cc"]="set" is still written into the session (views.py:216-218) but is never consumed. (c) sharedShapes COOKIES/HEADERS SUMMARY: delete the XSRF-TOKEN cookie set/clear claims entirely; logout's fs_cc='clear' likewise has no client-visible effect. (d) sharedShapes csrf_token paragraph: the token "must merely be present at response.csrf_token" — drop "and in the XSRF-TOKEN cookie". The response.csrf_token JSON key IS still emitted everywhere claimed (flask_wtf.csrf.generate_csrf works without CSRFProtect; base_render_json utils.py:1265-1266). A C# reimplementation must NOT set an XSRF-TOKEN cookie to be byte/header-identical.

2. MISSING ERROR PATH — POST /api/login with Content-Type: application/json and a MALFORMED JSON body: build_form_from_request calls request.get_json() non-silently when request.content_length and request.is_json (/tmp/fst/flask_security/forms.py:1090-1092), so Werkzeug raises BadRequest before the form ever exists → Flask's default error handler returns 400 with the standard HTML error page ("<!doctype html>... Bad Request ..."), NOT the {"meta","response"} envelope (OTS registers no JSON error handler for 400). Likewise a syntactically valid JSON body that is not an object (e.g. ["a","b"]) raises inside MultiDict(...) → generic 500 HTML. Same applies to any Flask-Security view. (The token-from-JSON-body path in _request_loader is unaffected — it uses get_json(silent=True), core.py:730-732.)

3. MINOR WORDING — sideEffects of POST /api/login: the dummy hash_password timing-equalization call happens only when NO user was found (forms.py:598-605) or when the found user has no password set (forms.py:606-612). For an EXISTING user with a wrong password, verify_and_update_password performs the real hash and track_failed_authn is called — there is no additional dummy hash (forms.py:614-618). The contract conflates these ("Failed logins with an existing user ... perform a dummy hash_password").

4. TRIVIAL — Cache-Control header value on security-blueprint responses serializes in insertion order of the CACHE_CONTROL dict {"private": True, "no-store": True} (core.py:359; utils.py:1213-1218), i.e. "private, no-store", not "no-store, private". Same directive set; only ordering differs.

Everything else re-verified as CORRECT, specifically: the {"meta":{"code":N},"response":{...}} envelope (views.py:151-159); success POST keys exactly {user:{}, csrf_token, tf_required:false} with user.authentication_token added only when 'include_auth_token' is present in query args (utils.py:1244-1262); error bodies omitting csrf_token/identity_attributes (base_render_json takes the json_error_response branch before `additional` is applied, utils.py:1236-1268); field_errors "" key renaming (utils.py:1330-1336); generic squashing of email/password/username field errors into duplicated form-level GENERIC_AUTHN_FAILED strings (views.py:199-208, forms.py:294-313); the un-squashed "Specified user does not exist" when neither identity field is supplied (forms.py:594-603); already-auth POST 400 {"errors":[...]} only (utils.py:1540-1544) and already-auth GET {user:{}, csrf_token, identity_attributes} (views.py:169-172, utils.py:1545-1546); identity_attributes == ["email","username"] (core.py:315-317, 1766-1780); exact 401 body {"meta":{"code":401},"response":{"errors":["You must sign in to view this resource."]}} with empty headers (decorators.py:52-71, core.py:419-422); exact 403 body {"meta":{"code":403},"response":{"errors":["You do not have permission to view this resource."]}} (decorators.py:123-135, core.py:418); token credential precedence JSON-body 'auth_token' > query 'auth_token' > 'Authentication-Token' header (core.py:725-732); mechanisms {'token','session'} tried token-first with no WWW-Authenticate when auth_required() has no args (decorators.py:389-416); token format {"ver":"5","uid":fs_uniquifier,"fs_paa":float,"exp":0} signed by URLSafeTimedSerializer(SECRET_KEY, salt="remember-salt") with TOKEN_MAX_AGE=None (core.py:947-964, 826-835, 294, 300; no fs_token_uniquifier anywhere in fsqla models or OTS); trackable side effects incl. naive-UTC datetime_factory (utils.py:226-240, core.py:1517-1519); unauth_csrf/handle_csrf no-ops under WTF_CSRF_ENABLED=False (decorators.py:453-462, 226-232); tf_enter returning None for OTS users (core.py:1133-1136, TWO_FACTOR_REQUIRED default False); OTS username rules and overridden USERNAME_DISALLOWED_CHARACTERS message (opentakserver/UsernameValidator.py:15-26, defaultconfig.py:235-238); and the roles_required-without-auth_required 403 gotcha (decorators.py:484-512 use Permission.can() then _unauthz_handler).


---

## Group: me-status-users

_core: /api/me, /api/status, /api/users_


### `GET /api/me`

**Auth:** @auth_required() with no args (api.py:389-390) → mechanisms tried in order: token, then session ('basic' excluded when unspecified; /tmp/fst/flask_security/decorators.py:301-424, ams={'session','token'} at decorators.py:392). Token via Authentication-Token header / auth_token query param / auth_token JSON-body key; or flask-login session cookie. Any authenticated active user; no role requirement. Missing/invalid/inactive-user token, JSON client → 401 {"meta":{"code":401},"response":{"errors":["You must sign in to view this resource."]}} (decorators.py:52-84); HTML client → 302 to /api/login?next=...


**Request:** No query params, no body read by the handler (api.py:389-396). (auth_token query/body/header consumed only by the auth layer.)


**Success:** 200, Content-Type: application/json. Body = current_user.to_json() (api.py:396 → models/user.py:51-54) — the full User.to_json() shape in sharedShapes, i.e. User.serialize() (user.py:33-49) plus a FRESH per-request "token". Literal example:
{"id":1,"username":"administrator","active":true,"last_login_at":"Wed, 26 Nov 2025 09:12:44 GMT","last_login_ip":"127.0.0.1","current_login_at":"Thu, 27 Nov 2025 08:01:02 GMT","current_login_ip":"127.0.0.1","email":null,"login_count":17,"euds":[{"uid":"ANDROID-123456","callsign":"VIPER","device":"SAMSUNG SM-G998B","os":"31","platform":"ATAK-CIV","version":"5.1.0.19","phone_number":null,"last_event_time":"Thu, 27 Nov 2025 07:59:10 GMT","last_status":"Connected","user_id":1,"team_id":null,"team_role":"Team Member"}],"video_streams":[{"network_timeout":10000,"uid":"8c2f0f1e-2b4a-4a1e-9c3d-1d2e3f4a5b6c","protocol":"rtsp","path":"stream1","buffer_time":null,"port":8554,"rover_port":null,"rtsp_reliable":1,"ignore_embedded_klv":null,"alias":null,"preferred_mac_address":null,"preferred_interface_address":null,"username":"administrator","ready":true}],"roles":[{"name":"administrator","description":null,"permissions":["administrator"],"update_timestamp":"Mon, 03 Nov 2025 12:00:00 GMT"}],"groups":[{"name":"__ANON__","distinguishedName":null,"created":"Mon, 03 Nov 2025 12:00:00 GMT","type":"SYSTEM","bitpos":2,"description":null}],"group_memberships":[{"username":"administrator","group_name":"__ANON__","direction":"IN","active":true},{"username":"administrator","group_name":"__ANON__","direction":"OUT","active":true}],"token":"eyJ2ZXIiOiAiNSIsICJ1aWQiOiAi...<itsdangerous URLSafeTimedSerializer payload.timestamp.signature>"}


**Errors:** 401 unauthn JSON body (see auth) when not authenticated and client wants JSON; 302 redirect to /api/login?next=... for HTML clients. No other error paths in the handler.


**Side effects:** None persisted. The "token" value is minted fresh every call (core.py:922-964: new fs_paa timestamp + new itsdangerous signing timestamp) so each GET /api/me returns a different, independently valid auth token; nothing is stored and no prior token is invalidated (verification is signature+fs_uniquifier based).


### `GET /api/status`

**Auth:** @auth_required() (api.py:213-214) — identical to /api/me: token (header/query/JSON-body) or session; any authenticated user. Failure: 401 {"meta":{"code":401},"response":{"errors":["You must sign in to view this resource."]}} for JSON clients, else 302 to /api/login.


**Request:** No query params or body read (api.py:213-280).


**Success:** 200, Content-Type: application/json (api.py:263-280). Keys:
- "online_euds": int — COUNT of euds rows WHERE last_status == 'Connected' (api.py:261-264). MUST compute from DB.
- "system_boot_time": str strftime "%Y-%m-%d %H:%M:%SZ" of psutil.boot_time() in host-local tz, e.g. "2025-11-20 06:00:01Z" (api.py:221-223,265). Stubbable.
- "system_uptime": float seconds since boot (api.py:224,266). Stubbable.
- "ots_start_time": str same "%Y-%m-%d %H:%M:%SZ" format of app.start_time (UTC datetime captured at process start, app.py:581) (api.py:267). MUST compute (= server process start).
- "ots_uptime": float seconds since app.start_time (api.py:226,268). MUST compute.
- "cpu_time": {"user": float, "system": float, "idle": float} — psutil.cpu_times() (api.py:228-229,269). Stubbable.
- "cpu_percent": float — psutil.Process().cpu_percent() of the server process; module-level Process object, first call returns 0.0 (api.py:45,270). Stubbable.
- "load_avg": array of exactly 3 floats — psutil.getloadavg() tuple (api.py:271). Stubbable.
- "memory": {"total": int bytes, "available": int, "used": int, "free": int, "percent": float} — psutil.virtual_memory() (api.py:231-238,272). Stubbable.
- "disk_usage": {"total": int, "used": int, "free": int, "percent": float} — psutil.disk_usage("/") (api.py:240-246,273). Stubbable.
- "ots_version": str — literal "1.8.3" (opentakserver/__init__.py:2; api.py:274). MUST match exactly for client version checks.
- "uname": {"system": str, "node": str, "release": str, "version": str, "machine": str} — platform.* (api.py:253-259,275). Stubbable.
- "os_release": on Linux = the parsed /etc/os-release dict (VARIABLE keys: NAME, ID, PRETTY_NAME, VERSION_ID, VERSION_CODENAME, ...); on any failure/non-Linux = exactly {"NAME": null, "PRETTY_NAME": null, "VERSION": null, "VERSION_CODENAME": null} (api.py:248-251,276). The 4-null-key dict is a faithful stub.
- "python_version": str e.g. "3.11.9" (api.py:277). Stubbable (hardcode acceptable).
Literal example:
{"online_euds":2,"system_boot_time":"2025-11-20 06:00:01Z","system_uptime":612345.678901,"ots_start_time":"2025-11-26 22:14:03Z","ots_uptime":35276.123456,"cpu_time":{"user":12345.67,"system":2345.89,"idle":987654.32},"cpu_percent":1.3,"load_avg":[0.52,0.48,0.44],"memory":{"total":16777216000,"available":8123456789,"used":7890123456,"free":1234567890,"percent":51.6},"disk_usage":{"total":500107862016,"used":250053931008,"free":225048537600,"percent":52.6},"ots_version":"1.8.3","uname":{"system":"Linux","node":"ots-server","release":"6.8.0-45-generic","version":"#45-Ubuntu SMP ...","machine":"x86_64"},"os_release":{"NAME":"Ubuntu","ID":"ubuntu","PRETTY_NAME":"Ubuntu 24.04.1 LTS","VERSION":"24.04.1 LTS (Noble Numbat)","VERSION_ID":"24.04","VERSION_CODENAME":"noble","ID_LIKE":"debian","HOME_URL":"https://www.ubuntu.com/","SUPPORT_URL":"https://help.ubuntu.com/","BUG_REPORT_URL":"https://bugs.launchpad.net/ubuntu/","PRIVACY_POLICY_URL":"https://www.ubuntu.com/legal/terms-and-policies/privacy-policy","UBUNTU_CODENAME":"noble","LOGO":"ubuntu-logo"},"python_version":"3.11.9"}


**Errors:** Only the shared 401 unauthn path (JSON body above / 302 for HTML). Handler itself has no error branches (the os_release try/except falls back to the 4-null-key dict, api.py:248-251).


**Side effects:** None. Read-only.


### `GET /api/users`

**Auth:** @roles_accepted("administrator") ONLY — no @auth_required (user_api.py:440-441; flask_security decorators.py:515-539). Authentication still occurs implicitly via flask-login (session cookie or Authentication-Token header / auth_token query param / auth_token JSON-body key, core.py:716-749). CRITICAL: BOTH an unauthenticated request AND an authenticated non-administrator get the UNAUTHZ response: 403 {"meta":{"code":403},"response":{"errors":["You do not have permission to view this resource."]}} when client wants JSON (decorators.py:121-134), plain werkzeug 403 HTML otherwise. There is NO 401 path on this endpoint.


**Request:** Query params (all optional):
- username: bleach.clean()ed then EXACT equality filter User.username == value — NOT ilike/partial (user_api.py:457 → api.py:48-53). bleach HTML-escapes the filter value only (no stored mutation); e.g. ?username=a<b filters on "a&lt;b".
- page: int, default 1 (api.py:58).
- per_page: int, default 10 (api.py:59). ("page_size" is NOT read anywhere.)
- sort_by: User column attribute name (model User passed at user_api.py:459, api.py:69-84); string columns compared case-insensitively via lower().
- sort_direction: "desc" → descending; any other value or absent → ascending.
No body read. Validation errors: non-integer page/per_page → 400 {"success": false, "error": "Invalid page or per_page number"} (api.py:60-65, Content-Type application/json, message NOT localized); unknown sort_by → 400 {"success": false, "error": "Invalid sort column: <sort_by>"} (api.py:85-96, localized via gettext).


**Success:** 200, Content-Type: application/json. Pagination wrapper (api.py:101-117): {"results": [User.to_json(), ...], "total_pages": int, "current_page": int, "per_page": int, "total": int}. Each element is the COMPLETE User.to_json() documented in sharedShapes — including nested euds/video_streams/roles/groups/group_memberships AND a freshly minted, fully valid "token" FOR EACH LISTED USER (admin receives usable auth tokens of all users — reproduce exactly for byte-shape parity, but note the security implication). Duplicate identical user dicts are dropped from results (api.py:112) while "total" remains the raw row count. Literal example:
{"results":[{"id":1,"username":"administrator","active":true,"last_login_at":"Wed, 26 Nov 2025 09:12:44 GMT","last_login_ip":"127.0.0.1","current_login_at":"Thu, 27 Nov 2025 08:01:02 GMT","current_login_ip":"127.0.0.1","email":null,"login_count":17,"euds":[],"video_streams":[],"roles":[{"name":"administrator","description":null,"permissions":["administrator"],"update_timestamp":"Mon, 03 Nov 2025 12:00:00 GMT"}],"groups":[],"group_memberships":[],"token":"eyJ2ZXIiOiAi..."},{"id":2,"username":"alice","active":true,"last_login_at":null,"last_login_ip":null,"current_login_at":null,"current_login_ip":null,"email":null,"login_count":null,"euds":[],"video_streams":[],"roles":[{"name":"user","description":null,"permissions":["user-read","user-write"],"update_timestamp":"Mon, 03 Nov 2025 12:00:00 GMT"}],"groups":[],"group_memberships":[],"token":"eyJ2ZXIiOiAi..."}],"total_pages":1,"current_page":1,"per_page":10,"total":2}


**Errors:** 1) 403 unauthz JSON {"meta":{"code":403},"response":{"errors":["You do not have permission to view this resource."]}} — anonymous OR non-admin (JSON client); plain 403 HTML for non-JSON clients.
2) 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to manage users"} when config OTS_ENABLE_LDAP is true (user_api.py:443-454; default False, defaultconfig.py:96).
3) 400 {"success": false, "error": "Invalid page or per_page number"} — non-integer page/per_page (api.py:60-65).
4) 400 {"success": false, "error": "Invalid sort column: <sort_by>"} — bad sort_by attribute (api.py:85-96).
5) 404 werkzeug text/html error page (NOT JSON) — page<1, per_page<1, or page beyond last page with results (Flask-SQLAlchemy db.paginate error_out=True, api.py:98).


**Side effects:** Read-only on OTS data, but every response mints one fresh valid auth token per returned user (User.to_json() → get_auth_token(), user.py:51-54); nothing persisted, no tokens invalidated.


### Shared shapes (me-status-users)

ALL paths below are relative to repo root /Users/matthew/projects/A-STSC/OpenTAKServer unless absolute.

=== JSON RENDERING (applies to every response) ===
Flask DefaultJSONProvider (no custom provider registered in opentakserver/app.py): keys sorted alphabetically, compact separators; datetime/date values are rendered as RFC-1123 HTTP dates, e.g. "Thu, 27 Nov 2025 08:01:02 GMT" (werkzeug http_date; DB datetimes are naive and get a literal "GMT" suffix). null for None.

=== AUTH TOKEN TRANSPORT (Flask-Security-Too 5.8.3, /tmp/fst/flask_security/core.py:716-749 _request_loader) ===
Token is read from (increasing precedence): "Authentication-Token" header (SECURITY_TOKEN_AUTHENTICATION_HEADER default, core.py:293), "auth_token" query param (SECURITY_TOKEN_AUTHENTICATION_KEY, core.py:292), "auth_token" key of a JSON request body. Token = itsdangerous URLSafeTimedSerializer([SECRET_KEY], salt="remember-salt").dumps({"ver":"5","uid":"<user.fs_uniquifier>","fs_paa":<float unix time>,"exp":0}) — see core.py:922-964 get_auth_token() and core.py:826-834 _get_serializer; OTS User model has NO fs_token_uniquifier (fsqla v3, /tmp/fst/flask_security/models/fsqla_v3.py), so uid=fs_uniquifier and changing password invalidates tokens. parse_auth_token (utils.py:557-592) verifies signature (TOKEN_MAX_AGE default None = no age limit) and exp==0 means no expiry. Session-cookie auth (flask-login "session" cookie) also works for all three endpoints.

=== UNAUTHENTICATED (401) BODY — @auth_required() failure, decorators.py:52-84 default_unauthn_handler ===
When client "wants JSON" (request.is_json OR Accept best-match is application/json, utils.py default_want_json):
HTTP 401, Content-Type: application/json
{"meta": {"code": 401}, "response": {"errors": ["You must sign in to view this resource."]}}
(message core.py:419-422 "UNAUTHENTICATED"; envelope views.py:151-158 default_render_json; json_error_response utils.py:1301-1341 — NOTE: "field_errors" key is ABSENT when only errors passed). Otherwise (HTML client): 302 redirect to /api/login?next=<simplified original URL> (SECURITY_URL_PREFIX="/api", defaultconfig.py:214). Messages are flask-babel localized per Accept-Language; English strings given.

=== UNAUTHORIZED (403) BODY — @roles_accepted failure, decorators.py:121-134 default_unauthz_handler ===
JSON wanted: HTTP 403, Content-Type: application/json
{"meta": {"code": 403}, "response": {"errors": ["You do not have permission to view this resource."]}}
(message core.py:418 "UNAUTHORIZED"). HTML client: plain werkzeug 403 HTML page (no SECURITY_UNAUTHORIZED_VIEW set). IMPORTANT: @roles_accepted("administrator") endpoints have NO @auth_required — an anonymous/invalid-token request gets this 403 (NOT 401), because flask-principal Permission.can() just fails (decorators.py:515-539). A valid token still authenticates via flask-login request_loader even without @auth_required.

=== PAGINATION WRAPPER — paginate() opentakserver/blueprints/ots_api/api.py:56-117 ===
Reads query params: "page" (int, default 1 when absent, api.py:58), "per_page" (int, default 10, api.py:59) — "page_size" is NEVER read; and when a model is passed: "sort_by" (column attr name) + "sort_direction" ("desc" → DESC, anything else/absent → ASC, api.py:69-84; string-typed columns sorted case-insensitively via lower()).
Success body: {"results": [row.to_json(), ...], "total_pages": <int pagination.pages>, "current_page": <int requested page>, "per_page": <int requested per_page>, "total": <int total matching rows>}. Duplicate to_json() dicts are dropped from results (dict equality, api.py:109-113) but "total" stays the unfiltered count (api.py:115).
Errors: non-integer page/per_page → 400 {"success": false, "error": "Invalid page or per_page number"} (api.py:60-65, NOT localized); invalid sort_by attr → 400 {"success": false, "error": "Invalid sort column: <sort_by>"} (api.py:85-96, localized); page<1 / per_page<1 / page past last page → Flask-SQLAlchemy db.paginate error_out=True aborts 404 (werkzeug text/html error page, no JSON).

=== search() helper api.py:48-53 ===
search(query, Model, field): reads query param of same name; if present, bleach.clean()s it (HTML-escapes e.g. "<" → "&lt;") then adds WHERE Model.field == cleaned_value — EXACT equality, NOT ilike/substring. bleach only mutates the filter value here (no stored data).

=== User.serialize() — opentakserver/models/user.py:33-49 ===
{"id": int, "username": str, "active": bool, "last_login_at": HTTP-date str|null, "last_login_ip": str|null, "current_login_at": HTTP-date str|null, "current_login_ip": str|null, "email": str|null, "login_count": int|null, "euds": [EUD.serialize()...], "video_streams": [VideoStream.serialize()...], "roles": [Role.serialize()...], "groups": [Group.serialize()...], "group_memberships": [GroupUser.to_json()...]}
(trackable columns from fsqla FsUserMixin, /tmp/fst/flask_security/models/fsqla.py:98-132; SECURITY_TRACKABLE=True defaultconfig.py:207).

=== User.to_json() — user.py:51-54 ===
serialize() + {"token": <FRESH auth token string>} — get_auth_token() mints a NEW signed token on EVERY call (fs_paa = time.time(), itsdangerous timestamp), so the value differs every request; it is a fully valid login token for that user. No DB row is written.

=== Role.serialize() — opentakserver/models/role.py:11-17 ===
{"name": str, "description": str|null, "permissions": [str,...]|null, "update_timestamp": HTTP-date str}
permissions column is AsaList (comma-separated in DB) exposed as a JSON array; seeded roles (app.py:531-537): role "user" → ["user-read","user-write"] (order may vary; stored from a Python set), role "administrator" → ["administrator"]. update_timestamp is the Role.update_datetime column.

=== Group.serialize() — opentakserver/models/Group.py:85-93 ===
{"name": str, "distinguishedName": str|null, "created": HTTP-date str, "type": "SYSTEM"|"LDAP", "bitpos": int, "description": str|null}
(NOTE: serialize(), used inside User, keeps bitpos as a plain int; Group.to_json() — NOT used here — would add "id" and binary-string bitpos.)

=== GroupUser.to_json() — opentakserver/models/GroupUser.py:38-44 ===
{"username": str, "group_name": str, "direction": "IN"|"OUT", "active": bool}
(a user typically has one IN and one OUT membership row per group).

=== EUD.serialize() — opentakserver/models/EUD.py:55-69 ===
{"uid": str, "callsign": str|null, "device": str|null, "os": str|null, "platform": str|null, "version": str|null, "phone_number": int|null, "last_event_time": HTTP-date str|null, "last_status": str|null ("Connected"/"Disconnected"), "user_id": int|null, "team_id": int|null, "team_role": str|null}

=== VideoStream.serialize() — opentakserver/models/VideoStream.py:40-56 ===
{"network_timeout": int (default 10000), "uid": str|null, "protocol": str (default "rtsp"), "path": str, "buffer_time": int|null, "port": int (default 8554), "rover_port": int|null, "rtsp_reliable": int|null (default 1), "ignore_embedded_klv": bool|null, "alias": str|null, "preferred_mac_address": str|null, "preferred_interface_address": str|null, "username": str|null, "ready": bool}

Blueprints registered with NO url_prefix: api_blueprint and user_api_blueprint nest under ots_api blueprint (opentakserver/blueprints/ots_api/__init__.py:27-47), registered on app in app.py:329/378, so routes are exactly /api/me, /api/status, /api/users. Security() initialized with all default handlers (app.py:222-228) — no custom unauthn/unauthz/render_json overrides.


### Audit pass (fully verified)

FULLY CORRECT — no key-set, param-name, casing, status-code, or error-body corrections needed. Audit verified against source:

- /api/me (api.py:389-396) and /api/status (api.py:213-280): handler code matches exactly. Status response has exactly the 14 documented keys (api.py:263-278); os_release fallback dict keys confirmed (api.py:251); ots_version "1.8.3" confirmed (opentakserver/__init__.py:2); module-level psutil.Process at api.py:45.
- /api/users (user_api.py:440-459): @roles_accepted("administrator") with NO @auth_required confirmed (line 440-441), LDAP 400 body confirmed (443-454), search on "username" (457), paginate(query, User) (459).
- paginate() (api.py:56-117): params "page"/"per_page" (never "page_size"), defaults 1/10, sort_by/sort_direction with "desc" check and func.lower() for String/Text/Unicode/UnicodeText columns, both 400 bodies verbatim, db.paginate error_out 404 — all confirmed.
- search() (api.py:48-53): bleach.clean + exact equality — confirmed.
- All serializers byte-match the contract: User.serialize (user.py:33-49, 14 keys) / to_json adds "token" (user.py:51-54); Role.serialize (role.py:11-17); Group.serialize with camelCase "distinguishedName" and int bitpos (Group.py:85-93); GroupUser.to_json {username, group_name, direction, active} (GroupUser.py:38-44); EUD.serialize 12 keys (EUD.py:55-69); VideoStream.serialize 14 keys (VideoStream.py:40-56).
- Flask-Security 5.8.3 claims all confirmed in /tmp/fst: UNAUTHENTICATED/UNAUTHORIZED strings (core.py:418-422), 401/403 envelope {"meta":{"code":N},"response":{"errors":[...]}} with "field_errors" absent (decorators.py:52-84, 121-134; views.py:151-158; utils.py:1301-1341), roles_accepted → unauthz handler even when anonymous (decorators.py:515-539), token transport precedence header < auth_token query < auth_token JSON body (core.py:722-731), TOKEN_AUTHENTICATION_HEADER "Authentication-Token" / KEY "auth_token" (core.py:292-293), remember_token_serializer salt "remember-salt" (core.py:300, 833, 1724), token payload {ver:"5", uid:fs_uniquifier, fs_paa:time.time(), exp:0} (core.py:947-964, TOKEN_EXPIRE_TIMESTAMP default lambda→0 core.py:295), TOKEN_MAX_AGE None (core.py:294), ams={"session","token"} when @auth_required() has no args (decorators.py:391), want_json = is_json OR Accept best (utils.py:1282-1299), parse_auth_token (utils.py:557-592). Config: SECURITY_URL_PREFIX="/api" (defaultconfig.py:214), SECURITY_TRACKABLE=True (207), OTS_ENABLE_LDAP=False (96). Blueprint nesting (ots_api/__init__.py:27-47, app.py:329/378), role seeding (app.py:531-536), app.start_time (app.py:581). No custom JSON provider or sort_keys/JSONIFY overrides anywhere in app.py/defaultconfig.py.

Two non-breaking precision notes (behavioral refinements, not contract errors):
1. For GET /api/users the paginate() duplicate-drop (api.py:109-113) can never actually fire: row.to_json() is called twice per row (once for the comparison dict, once appended) and each User.to_json() mints a token with a fresh fs_paa=time.time() plus a new itsdangerous timestamp, so no two User dicts ever compare equal. In practice results length always equals the page's raw row count. C# implementers can skip dedup logic for this endpoint with no observable difference.
2. There are two Security() init sites in app.py (222-228 and 363-369, the latter in an alternate init path); both use all-default handlers, so the contract's "no custom unauthn/unauthz/render_json overrides" holds for both.


---

## Group: user-mgmt

_user_api — admin user management (add/delete/password-reset/activate/deactivate)_


### `POST /api/user/add`

**Auth:** @roles_accepted('administrator') only — exact decorator chain: @user_api_blueprint.route('/api/user/add', methods=['POST']) then @roles_accepted('administrator') (user_api.py:28-29). Token (Authentication-Token header / auth_token query param / auth_token JSON key) or session cookie, resolved by FST loaders (core.py:701-749). Missing/invalid token AND authenticated-non-admin both → 403 {"meta": {"code": 403}, "response": {"errors": ["You do not have permission to view this resource."]}} (decorators.py:515-540, 121-134; see sharedShapes).


**Request:** JSON body. username (string, REQUIRED — key absent → bleach.clean(None) TypeError → 500 HTML, user_api.py:44), password (string, REQUIRED — same crash :45), confirm_password (string, REQUIRED — same crash :46; there is no default, so it is not optional despite the name), roles (array of strings, OPTIONAL — absent/empty/falsy → defaults to ["user"], :55-57). username, password, confirm_password are each bleach.clean()ed (:44-46) — FLAG: the PASSWORD is bleach-mutated BEFORE hashing (e.g. 'p&ss<word>' is stored as hash of 'p&amp;ss&lt;word&gt;'), and FST's login flow does NOT bleach passwords, so such users cannot log in with their typed password; do NOT replicate this mutation. Username validation (:48-50): UsernameValidator(app).validate(username) = FST UsernameUtil.validate (username_util.py:77-107) with OTS-overridden check_username (UsernameValidator.py:15-26): (1) empty username passes validation entirely (username_util.py:92-93 — empty-string username CAN be created); (2) if bleach.clean(username.strip(), strip=True) != username → error 'Username contains illegal characters' (username_util.py:94-96, msg core.py:584-587); (3) every character's Unicode category must start with L or N, or be '_' or '.' → else OTS-overridden msg 'Username can contain only letters, numbers, underscores, and periods' (UsernameValidator.py:19-25, defaultconfig.py:235-238); (4) NFKD-normalized length must satisfy 1 <= len <= 32 (SECURITY_USERNAME_MIN_LENGTH=1 defaultconfig.py:234; max 32 core.py:375) → else 'Username must be at least 1 characters and less than 32 characters' (username_util.py:103-106, core.py:577-583). Any validation error → 400 {"success": false, "error": "<msg>"} (:50). NOTE: the normalized username returned by validate() is DISCARDED — the pre-normalization bleached username is what gets stored (:90-91). Then password != confirm_password → 400 (:52-53). No password length or character rules here (unlike /api/user/password/reset). roles loop (:60-86): each role bleach.clean()ed, looked up with app.security.datastore.find_role(role) (exact name in Role table); duplicates de-duplicated (:85-86); the 'administrator'-role guard at :72-83 is unreachable dead code (caller already has administrator) but exists: role=='administrator' and caller not administrator → 403.


**Success:** 200, application/json, body exactly {"success": true} (user_api.py:94). Example: {"success": true}


**Errors:** 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to create users"} when OTS_ENABLE_LDAP (user_api.py:31-42). | 400 {"success": false, "error": "<username validation msg>"} — one of 'Username contains illegal characters' / 'Username can contain only letters, numbers, underscores, and periods' / 'Username must be at least 1 characters and less than 32 characters' (:48-50). | 400 {"success": false, "error": "Passwords do not match"} (:52-53). | 400 {"success": false, "error": "Role <role> does not exist"} — role is the bleached role name (:64-70). | 403 {"success": false, "error": "Only administrators can add users to the administrators role"} (:72-83, dead code in practice). | 400 {"success": false, "error": "User <username> already exists"} (:95-105). | 403 FST unauthz JSON (sharedShapes) if not admin/unauthenticated. | 500 HTML if username/password/confirm_password key absent; 415/400 HTML for missing/malformed JSON body (sharedShapes).


**Side effects:** Row inserted into user table via datastore.create_user(username=<bleached username>, password=hash_password(<bleached password>), roles=roles_cleaned) + roles_users association rows; datastore auto-fills active=true, fs_uniquifier=uuid4().hex, fs_webauthn_user_handle=uuid4().hex (datastore.py:214-228, 432-472); db.session.commit() (:93). New user can authenticate immediately. email is NOT settable via this endpoint (stays NULL).


### `POST /api/user/delete`

**Auth:** @roles_accepted('administrator') (user_api.py:108-109). Same 403 unauthz behavior as sharedShapes for missing/invalid/non-admin credentials.


**Request:** JSON body. username (string, REQUIRED — key absent → bleach.clean(None) TypeError → 500 HTML, user_api.py:124); bleach.clean()ed. Protections: cannot delete yourself — username == current_user.username → 400 (:126-130). There is NO protection against deleting OTHER administrator accounts (any non-self user is deletable).


**Success:** 200, application/json, body exactly {"success": true} (user_api.py:145-146). Example: {"success": true}


**Errors:** 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to delete users"} when OTS_ENABLE_LDAP (user_api.py:111-122). | 400 {"success": false, "error": "You can't delete your own account"} (:126-130). | Unknown username: find_user returns None, then user.id raises AttributeError inside the try, caught by `except BaseException` → 400 {"success": false, "error": "Failed to delete user: 'NoneType' object has no attribute 'id'"} (:134-143) — Python's literal AttributeError string is embedded in the body. | Any other exception during delete → 400 {"success": false, "error": "Failed to delete user: <str(exception)>"} (:140-143). | 403 FST unauthz JSON (sharedShapes). | 500/415/400 HTML for body problems (sharedShapes).


**Side effects:** GroupUser rows for the user deleted explicitly (sqlalchemy.delete(GroupUser).where(user_id==user.id), user_api.py:136) and again via the group_memberships relationship cascade='all, delete' (models/user.py:31). datastore.delete_user → db.session.delete(user) (datastore.py:474-479), commit (:145). SQLAlchemy default cascade (save-update only) on the other relationships (models/user.py:18-23) NULLs the FKs of dependents rather than deleting them: EUD.user_id → NULL (EUDs become unassigned, NOT reassigned; EUD.py:29 nullable FK), VideoStream, DataPackage, MissionInvitation, Token.username → NULL (Token.py:22), Certificate.username → NULL (Certificate.py:24). NO certificate revocation occurs. WebAuthn rows cascade-deleted (fsqla_v3.py:56-60). Deleted user's sessions and auth tokens immediately fail (user lookup by fs_uniquifier returns nothing).


### `POST /api/user/password/reset`

**Auth:** @roles_accepted('administrator') (user_api.py:149-150). Same 403 unauthz behavior as sharedShapes.


**Request:** JSON body. username (string, REQUIRED) and new_password (string, REQUIRED) — the field is named "new_password", NOT "password" (user_api.py:165-166). Both bleach.clean()ed; key absent → bleach.clean(None) TypeError → 500 HTML; key present but empty/falsy → 400 'Please specify a username and new password' (:168-174). FLAG: new_password is bleach-mutated before all checks and before hashing (:166) — do not replicate. Validation order after presence check: (1) len(cleaned new_password) < SECURITY_PASSWORD_LENGTH_MIN (8, defaultconfig.py:218) → 400 (:176-188); note length is measured AFTER bleach escaping, so e.g. 7-char 'a&bc<d>' becomes 17 chars and passes. (2) ':' in new_password or '@' in new_password → 400 'Passwords should not include @ or : characters' (user_api.py:190-199) — this @/:-rejection exists ONLY here, not on /api/user/add. (3) user lookup by exact username (:201).


**Success:** 200, application/json, body exactly {"success": true} (user_api.py:205). Example: {"success": true}


**Errors:** 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to reset passwords"} when OTS_ENABLE_LDAP (user_api.py:152-163). | 400 {"success": false, "error": "Please specify a username and new password"} (:168-174). | 400 {"success": false, "error": "Your password must be at least 8 characters long"} — 8 interpolated from SECURITY_PASSWORD_LENGTH_MIN (:176-188). | 400 {"success": false, "error": "Passwords should not include @ or : characters"} (:190-199). | 400 {"success": false, "error": "Could not find user <username>"} (:206-215). | 403 FST unauthz JSON (sharedShapes). | 500/415/400 HTML for body problems (sharedShapes).


**Side effects:** admin_change_password(user, new_password, False) (user_api.py:203) → changeable.py:76-92 → change_user_password(notify=False, autologin=False): user.password = hash_password(bleach-mutated new_password) (changeable.py:50), then _datastore.set_uniquifier(user) rotates fs_uniquifier to uuid4().hex (changeable.py:53-54, datastore.py:364-377); db.session.commit() (:204). Because OTS's User model has no fs_token_uniquifier (sharedShapes), the fs_uniquifier rotation INVALIDATES ALL outstanding auth tokens, session cookies and remember cookies for that user immediately (core.py:701-749). No self-reset guard: an admin resetting their own password invalidates their own current token/session. password_changed signal fires; no notification email (notify=False).


### `POST /api/user/activate`

**Auth:** @roles_accepted('administrator') (user_api.py:268-269). Same 403 unauthz behavior as sharedShapes.


**Request:** JSON body. username (string, REQUIRED but read with default: request.json.get('username', '') then bleach.clean (user_api.py:284) — missing key gives '' and a clean 400, no 500 crash). Empty/missing → 400 'Please specify the username to activate' (:285-291). User looked up by exact username (:293).


**Success:** 200 (implicit Flask default — handler returns jsonify without a status, user_api.py:305-308), application/json, body exactly {"success": true}. Example: {"success": true}


**Errors:** 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to activate users"} when OTS_ENABLE_LDAP (user_api.py:271-282). | 400 {"success": false, "error": "Please specify the username to activate"} (:284-291). | 400 {"success": false, "error": "User <username> does not exist"} (:293-303). | ALREADY ACTIVE: status 200 (NOT 400 — no status given, user_api.py:309-315) with body {"success": false, "error": "<username> is already activated"} — a 200 carrying success:false; replicate exactly. | 403 FST unauthz JSON (sharedShapes). | 415/400 HTML for missing/malformed JSON body (sharedShapes).


**Side effects:** datastore.activate_user sets user.active = true only if currently false (datastore.py:353-362); commit (:307). fs_uniquifier is NOT changed, so all tokens/sessions issued BEFORE a deactivation become valid again upon re-activation (loaders only gate on active, core.py:709,743).


### `POST /api/user/deactivate`

**Auth:** @roles_accepted('administrator') (user_api.py:218-219). Same 403 unauthz behavior as sharedShapes.


**Request:** JSON body. username (string, REQUIRED but read with default: request.json.get('username', '') then bleach.clean (user_api.py:234) — missing key gives '' and a clean 400). Empty/missing → 400 'Please specify the username to deactivate' (:235-241). User looked up by exact username (:243). NO self-deactivation guard — an admin can deactivate their own account (the request completes because auth was checked before the flag flip).


**Success:** 200 (implicit Flask default, user_api.py:255-258), application/json, body exactly {"success": true}. Example: {"success": true}


**Errors:** 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to deactivate users"} when OTS_ENABLE_LDAP (user_api.py:221-232). | 400 {"success": false, "error": "Please specify the username to deactivate"} (:234-241). | 400 {"success": false, "error": "User <username> does not exist"} (:243-253). | ALREADY INACTIVE: status 200 (NOT 400 — no status given, user_api.py:259-265) with body {"success": false, "error": "<username> is already deactivated"}. | 403 FST unauthz JSON (sharedShapes). | 415/400 HTML for missing/malformed JSON body (sharedShapes).


**Side effects:** datastore.deactivate_user sets user.active = false only if currently true (datastore.py:338-351); commit (:257). Immediately disables ALL authentication for that user: the session loader and the token loader both require user.active (core.py:709, 743), so existing sessions AND auth tokens stop working on the very next request and login is blocked — but nothing is rotated, so they resume working if the user is later re-activated via /api/user/activate.


### Shared shapes (user-mgmt)

ROUTING: user_api_blueprint is registered into ots_api with NO url_prefix (opentakserver/blueprints/ots_api/__init__.py:27,37; app.py:329,378), so paths are literal as declared in user_api.py.

== OTS ad-hoc envelopes (no wrapper) ==
Success: {"success": true} — exactly one key. Error: {"success": false, "error": "<English message>"} — exactly two keys. Produced by flask.jsonify → Content-Type: application/json; Flask's default JSON provider serializes with keys sorted alphabetically ("error" before "success"); messages pass through flask_babel.gettext (English literals below are the untranslated defaults).

== Flask-Security-Too 5.8.3 auth failure bodies ==
All five endpoints use ONLY @roles_accepted("administrator") (user_api.py:29,109,150,219,269) — NOT roles_required, and NO @auth_required. roles_accepted (/tmp/fst/flask_security/decorators.py:515-540) checks Flask-Principal Permission(RoleNeed("administrator")) and on failure calls default_unauthz_handler (decorators.py:121-134). CONSEQUENCE: a missing token, an invalid/expired token, AND a valid token for a non-administrator ALL produce the SAME response — there is no 401 path on these endpoints.
UNAUTHZ (403): if the request "wants JSON" (request.is_json i.e. Content-Type: application/json, OR Accept header best-match is application/json — default_want_json, utils.py:1282-1298) → status 403, Content-Type: application/json, body exactly:
  {"meta": {"code": 403}, "response": {"errors": ["You do not have permission to view this resource."]}}
(json_error_response utils.py:1301-1342 builds {"errors": [msg]} — "field_errors" key is ABSENT when no field errors; default_render_json views.py:151-158 wraps as {"meta": {"code": <code>}, "response": <payload>}; message text core.py:418.) If the request does NOT want JSON: SECURITY_UNAUTHORIZED_VIEW is unset in OTS → plain Werkzeug HTML 403 (decorators.py:126-134).
UNAUTHN (401) — for reference (used by @auth_required endpoints elsewhere, e.g. /api/user/assign_eud, NOT by these five): {"meta": {"code": 401}, "response": {"errors": ["You must sign in to view this resource."]}} (decorators.py:52-71; message core.py:419-422).

== Token/session mechanics ==
Token is read by FST's _request_loader (core.py:716-749) from, in precedence order: JSON body key "auth_token" (only when Content-Type is JSON, core.py:729-732) > query param "auth_token" > header "Authentication-Token" (config defaults core.py:292-293; OTS does not override). Session auth via Flask-Login cookie (_user_loader core.py:701-713). BOTH loaders require user.active == true (core.py:709, 743) and key the lookup on fs_uniquifier — OTS's User model (fsqla_v3.FsUserMixin, opentakserver/models/user.py:16) has NO fs_token_uniquifier column (verified: absent from /tmp/fst/flask_security/models/fsqla_v1/2/3.py and from OTS), so rotating fs_uniquifier kills sessions AND auth tokens simultaneously.

== bleach.clean mutation (DO NOT REPLICATE for passwords — flagged per endpoint) ==
bleach.clean(s) HTML-sanitizes: escapes & → &amp;, < → &lt;, > → &gt; in text and in any non-allowlisted tag, but KEEPS bleach's default allowed tags verbatim (a, abbr, acronym, b, blockquote, code, em, i, li, ol, strong, ul); quotes ' and " are NOT escaped. Verified with bleach 6.x: 'pass&word'→'pass&amp;word'; 'p<w>d'→'p&lt;w&gt;d'; '<script>x</script>'→'&lt;script&gt;x&lt;/script&gt;'; 'tag<b>bold</b>'→unchanged; "it's", 'a"b', 'at@sign:colon' → unchanged.

== Missing-key crash pattern ==
Wherever the handler does bleach.clean(request.json.get("x")) WITHOUT a default (add: username/password/confirm_password user_api.py:44-46; delete: username :124; password/reset: username/new_password :165-166), a request whose JSON body omits that key passes None to bleach.clean → TypeError → HTTP 500 with Flask's default HTML error page (OTS registers no error handlers — grep over opentakserver/ finds none). activate/deactivate use .get("username", "") (user_api.py:234,284) and return clean 400s instead. A request without Content-Type: application/json makes request.json raise → 415 Werkzeug HTML page; malformed JSON → 400 Werkzeug HTML page (these occur AFTER the roles check but BEFORE the LDAP check only in the sense that the LDAP check precedes any request.json access — LDAP-enabled servers return the LDAP 400 without touching the body).

== LDAP mode (all five) ==
Every handler begins with `if app.config.get("OTS_ENABLE_LDAP")` → 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to <verb>"} (add :31-42 "create users"; delete :111-122 "delete users"; password/reset :152-163 "reset passwords"; deactivate :221-232 "deactivate users"; activate :271-282 "activate users"). Default OTS_ENABLE_LDAP = False (defaultconfig.py:96), so in default config this branch never fires.

== Roles table ==
Role names are validated against the DB Role table via datastore.find_role (exact name match). Seeded at startup: "user" (permissions {user-read,user-write}) and "administrator" (permissions {administrator}) (app.py:531-537); other roles may exist if created. Passwords are hashed with hash_password() — SECURITY_PASSWORD_HASH default "argon2" (core.py:146).


### Audit pass (fully verified)

The contract is fully correct. Every endpoint path, decorator chain, param name, status code, error-body key set and message string was re-verified against opentakserver/blueprints/ots_api/user_api.py, opentakserver/UsernameValidator.py, opentakserver/models/* (user.py, EUD.py:29, Token.py:21-22, Certificate.py:24, VideoStream.py:31, DataPackage.py:34, MissionInvitation.py:34), opentakserver/defaultconfig.py (:96, :218, :234-238), opentakserver/app.py (:329, :378, :531-537), opentakserver/blueprints/ots_api/__init__.py (:37, no url_prefix), and the Flask-Security-Too 5.8.3 source at /tmp/fst (decorators.py roles_accepted/default_unauthz_handler/default_unauthn_handler; utils.py default_want_json/json_error_response — no field_errors key when absent; views.py:151-158 default_render_json; core.py _user_loader/_request_loader token precedence JSON-body auth_token > query auth_token > Authentication-Token header, active-gating, UNAUTHORIZED/UNAUTHENTICATED messages at 418-422, USERNAME_* messages at 577-591, TOKEN_AUTHENTICATION_KEY/HEADER at 292-293, PASSWORD_HASH=argon2 at 146, USERNAME_MAX_LENGTH=32 at 375; username_util.py validate flow incl. empty-username-passes and discarded normalization; changeable.py admin_change_password/change_user_password hash+set_uniquifier; datastore.py _prepare_create_user_args defaults incl. fs_webauthn_user_handle, activate/deactivate/set_uniquifier/create_user/delete_user; fsqla models — no fs_token_uniquifier column in v1/v2/v3, WebAuthn cascade='all, delete' in fsqla_v3.py:56-61). No wrong keys, no missing keys, no wrong param names, no casing errors, no wrong statuses; the two 200-with-success:false already-activated/deactivated paths, the dead-code 403 in /api/user/add, the NoneType AttributeError 400 body on delete, and all five LDAP 400 messages are exactly as the source produces. grep confirms no Flask errorhandler registrations in opentakserver/, and Flask is pinned to 3.1.3 (sorted JSON keys; 415 UnsupportedMediaType / 400 BadRequest HTML for body problems). Three purely ADDITIVE edge notes a C# implementer may want (none contradict the contract): (1) /api/user/add with a non-string element in roles (e.g. roles:[1]) hits bleach.clean(int) → TypeError → 500 HTML, same crash class as missing username/password keys; (2) /api/user/add with roles given as a JSON string (e.g. "user") iterates it character-by-character and typically returns 400 {"success": false, "error": "Role u does not exist"}; (3) on all five endpoints a body that is valid JSON but not an object (e.g. [] or "x") makes request.json.get raise AttributeError → 500 HTML. Bleach mutation claims could not be re-executed locally (no Python env with bleach available), but they match bleach 6.x documented default behavior (ALLOWED_TAGS incl. b; &, <, > escaped; quotes untouched) and the per-endpoint flags are correctly placed.


---

## Group: groups-channels

_OTS group management API (/api/groups*) — opentakserver/blueprints/ots_api/group_api.py, registered without URL prefix via ots_api blueprint (opentakserver/blueprints/ots_api/__init__.py:40, app.py:329/378)_


### `GET /api/groups`

**Auth:** Decorator: @roles_required("administrator") only (group_api.py:21-22). Token via ?auth_token= / Authentication-Token header / session cookie. Missing/invalid token OR non-admin → 403 {"meta":{"code":403},"response":{"errors":["You do not have permission to view this resource."]}} (never 401, since there is no auth_required). See sharedShapes for FST citations.


**Request:** Query params read: name, type, bitpos, active (exact-equality filters, each bleach.clean'd; group_api.py:50-53 via search() api.py:48-53), plus page (default 1), per_page (default 10), sort_by, sort_direction (paginate, api.py:56-96). All optional. WARNING: Group has NO 'active' column — passing ?active=<nonempty> raises AttributeError in search() → unhandled 500 HTML (Group.py has no active attr; group_api.py:53). Portal cross-check (portal app/ots.py:246-257): sends page, page_size, name, active — note 'page_size' is NOT read by the server (it reads per_page), so portal page size silently defaults to 10; and portal's active param triggers the 500 above if ever used.


**Success:** 200 application/json, pagination wrapper (see sharedShapes) with results = [Group.to_json() ...]. Literal example: {"results": [{"name": "__ANON__", "distinguishedName": null, "created": "Thu, 27 Nov 2025 10:15:32 GMT", "type": "SYSTEM", "bitpos": "10", "description": null, "id": 1}, {"name": "Blue Team", "distinguishedName": null, "created": "Thu, 27 Nov 2025 10:15:32 GMT", "type": "SYSTEM", "bitpos": "11", "description": "Blue team channel", "id": 2}], "total_pages": 1, "current_page": 1, "per_page": 10, "total": 2}. bitpos is a binary STRING (Group.py:98).


**Errors:** 400 {"success": false, "error": "LDAP is enabled. Please view and edit groups on your LDAP server"} if OTS_ENABLE_LDAP (group_api.py:36-47). 400 {"success": false, "error": "Invalid page or per_page number"} (api.py:60-65). 400 {"success": false, "error": "Invalid sort column: <sort_by>"} (api.py:86-95). 404 HTML for out-of-range page (flask-sqlalchemy error_out). 500 HTML if ?active= supplied. 403 FST unauthz JSON (see auth).


**Side effects:** None.


### `GET /api/groups/all`

**Auth:** Decorator: @auth_required() — ANY authenticated user, no role (group_api.py:58-59). Missing/invalid auth → 401 {"meta":{"code":401},"response":{"errors":["You must sign in to view this resource."]}} (JSON clients) or 302 to /api/login?next=... (HTML clients).


**Request:** No params read. (Not called by the portal; included because it is in group_api.py and mirrors /api/me semantics.)


**Success:** 200 application/json, bare JSON ARRAY (no wrapper) of Group.to_json(). Admin: every group (group_api.py:101-104). Non-admin: only groups where the caller has a direction=OUT membership, deduped by name (group_api.py:88-99). LDAP mode (group_api.py:68-86): array built from LDAP groups whose cn starts with OTS_LDAP_GROUP_PREFIX (default "ots_", defaultconfig.py:107) and does not end _read/_write; items are to_json() of transient Groups: id = LDAP entryuuid (string), name = cn, distinguishedName = dn, type = "LDAP", created = null, description = null, bitpos = binary string of next free bitpos. Example (non-LDAP): [{"name": "Blue Team", "distinguishedName": null, "created": "Thu, 27 Nov 2025 10:15:32 GMT", "type": "SYSTEM", "bitpos": "11", "description": "Blue team channel", "id": 2}]


**Errors:** 401 FST unauthn JSON only (see auth); no handler-level error paths.


**Side effects:** None.


### `POST /api/groups`

**Auth:** @roles_required("administrator") (group_api.py:261-262). Missing/invalid token or non-admin → 403 FST unauthz JSON (sharedShapes).


**Request:** JSON body: name (required), description (optional). Both bleach.clean'd BEFORE storage — stored values are mutated ("A&B" → "A&amp;B") (group_api.py:283-288). Missing name key → 400 {"success": false, "error": "Missing name"} (group_api.py:280-281). Non-JSON request body → werkzeug 415 HTML; malformed JSON → 400 HTML; JSON array body → AttributeError 500 HTML (request.json.keys() at line 280). Portal cross-check (portal app/ots.py:259-264): sends {"name": name} plus "description" only when truthy — exact match.


**Success:** 200 application/json {"success": true} (group_api.py:321).


**Errors:** 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to add groups"} (group_api.py:269-278). 400 {"success": false, "error": "Missing name"} (280-281). 400 {"success": false, "error": "<name> group already exists"} on duplicate (bleached) name (group_api.py:300-306, gettext "%(name)s group already exists" substituted). 500 {"success": false, "error": "Failed to add <name> group: <exception str>"} on DB error (308-319). 403 FST unauthz JSON.


**Side effects:** Inserts groups row: name=<bleached>, type="SYSTEM", description=<bleached|null>, bitpos=max(bitpos)+1 (or 3 if empty; Group.py:33-35,68-77), created=process-start UTC timestamp (static column default). New group then appears in GET /api/groups, /api/groups/all, Marti group APIs.


### `PUT /api/groups`

**Auth:** @roles_required("administrator") (group_api.py:324-325). 403 FST unauthz JSON on missing/invalid token or non-admin.


**Request:** JSON body fields (group_api.py:349-351), NONE bleached: users — list of usernames (required, may be empty list); group_name — exact stored group name (required; must match post-bleach stored value, see sharedShapes bleach note); direction — must be literal "IN" or "OUT" (required; case-sensitive, group_api.py:364). Semantics: APPEND-ONLY — adds one membership row per (user, group, direction); it does NOT replace existing membership and does NOT touch the other direction. Duplicate membership (composite PK user_id+group_id+direction) → IntegrityError silently rolled back, still success (group_api.py:399-403), i.e. idempotent per user. Portal cross-check (portal app/ots.py:276-284): sends {"users": [username], "group_name": group_name, "direction": direction} with direction defaulting to "IN" — exact match; portal adds one user per call.


**Success:** 200 application/json {"success": true} (group_api.py:405).


**Errors:** 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to add users to groups"} (336-347). 400 {"success": false, "error": "Please provide a list of users, group name, and direction"} if any of the three fields is null/absent (353-362). 400 {"success": false, "error": "Direction must be IN or OUT"} (364-365). 400 {"success": false, "error": "User <username> does not exist"} — checked per user INSIDE the loop (368-378). 400 {"success": false, "error": "Group <group_name> does not exist"} — also inside the loop (380-392). 403 FST unauthz JSON. NOTE: because validation is per-iteration, earlier users in the list are already committed before a later 400 is returned (partial success).


**Side effects:** Inserts groups_users rows (user_id, group_id, direction, enabled=true default). Memberships then appear in GET /api/groups/members, /api/me group_memberships+groups, and non-admin /api/groups/all (OUT only). No RabbitMQ binding is performed here (binding happens when the EUD subscribes via Marti API).


### `DELETE /api/groups`

**Auth:** @roles_required("administrator") (group_api.py:408-409). 403 FST unauthz JSON on missing/invalid token or non-admin.


**Request:** Query param: group_name (required, non-empty; exact name "group_name" — group_api.py:424), bleach.clean'd before lookup (427). The reserved group "__ANON__" cannot be deleted (428-432). Portal cross-check (portal app/ots.py:266-270): sends params={'group_name': group_name} — exact match.


**Success:** 200 application/json {"success": true} (group_api.py:472).


**Errors:** 400 {"success": false, "error": "LDAP is enabled, please use your LDAP server to delete groups"} (411-422). 400 {"success": false, "error": "Missing group name"} if group_name absent or empty (424-425). 400 {"success": false, "error": "The __ANON__ group cannot be deleted"} (428-432). 404 {"success": false, "error": "No such group: <group_name>"} — uses the RAW (un-bleached) request.args value in the message (435-448). 500 {"success": false, "error": "Failed to delete <group_name>: <exception str>"} (455-470). 403 FST unauthz JSON.


**Side effects:** Deletes ALL groups_users membership rows for the group, then the groups row itself (group_api.py:452-454). No RabbitMQ unbinding and no bitpos compaction. Group disappears from all group listings and member users' /api/me.


### `GET /api/groups/members`

**Auth:** @roles_required("administrator") (group_api.py:109-110). 403 FST unauthz JSON on missing/invalid token or non-admin.


**Request:** Query param: name (required — NOTE the param is 'name' here but 'group_name' on the DELETE routes; group_api.py:132), bleach.clean'd before lookup (136). Portal cross-check (portal app/ots.py:271-275): sends params={'name': group_name} — exact match.


**Success:** 200 application/json, bare JSON ARRAY (returned as a plain Python list, Flask auto-jsonifies; group_api.py:142-154). One object per groups_users row (a user with IN and OUT appears twice): {"username": str (member.user.username), "direction": "IN"|"OUT", "active": bool (GroupUser.enabled, default true)}. Literal example: [{"username": "alice", "direction": "OUT", "active": true}, {"username": "alice", "direction": "IN", "active": true}, {"username": "bob", "direction": "OUT", "active": true}]. Empty group → []. NOTE: key set differs from GroupUser.to_json() — there is NO group_name key here.


**Errors:** 400 {"success": false, "error": "LDAP is enabled. Please view and edit groups on your LDAP server"} (119-130). 400 {"success": false, "error": "Please specify a group name"} if name missing/empty (133-134; literal string, NOT gettext — never localized). 404 {"success": false, "error": "Group <bleached name> not found"} (138-139; f-string, NOT gettext). 403 FST unauthz JSON.


**Side effects:** None.


### `DELETE /api/groups/members`

**Auth:** @roles_required("administrator") (group_api.py:157-158). 403 FST unauthz JSON on missing/invalid token or non-admin.


**Request:** Query params (all required, all bleach.clean'd at group_api.py:188-190): username, group_name, direction. direction must equal "IN" or "OUT" after bleaching (192). Portal cross-check (portal app/ots.py:285-293): sends params={'username', 'group_name', 'direction'} with direction defaulting to 'IN' — exact match.


**Success:** 200 application/json {"success": true} (group_api.py:241). Idempotent: deleting a non-existent membership still returns success (filter_by(...).delete() of 0 rows).


**Errors:** 400 {"success": false, "error": "LDAP is enabled. Please view and edit groups on your LDAP server"} (160-171). 400 {"success": false, "error": "Please provide the username, group name, and direction"} if any param missing/empty (177-186). 400 {"success": false, "error": "Invalid direction: <direction>"} (192-201, gettext substituted). 404 {"success": false, "error": "User <username> not found"} (203-213). 404 — BUG, byte-exact body: {"success": false, "error": "Group %(group_name)s not found"} — the placeholder is LITERAL in the response because gettext is called without kwargs (group_api.py:217; flask_babel returns the msgid untouched). 500 {"success": false, "error": "Failed to remove <username> from <group_name>: <exception str>"} if the delete/commit or the RabbitMQ unbind throws (219-258) — note the DB delete is already COMMITTED before RabbitMQ runs, so a 500 here can still have removed the membership. 403 FST unauthz JSON.


**Side effects:** Deletes the groups_users row matching (group_id, user_id, direction) and commits (group_api.py:220-223). Then opens a RabbitMQ connection (guest/guest@127.0.0.1 by default, defaultconfig.py:53-55) and for EACH of the user's EUDs executes queue_unbind(exchange="groups", queue=<eud.uid>, routing_key="<group_name>.<direction>") (group_api.py:225-239), immediately stopping live message routing for that group/direction. Membership disappears from GET /api/groups/members and the user's /api/me.


### Shared shapes (groups-channels)

## Group.serialize() (opentakserver/models/Group.py:85-93) — used by /api/me "groups"
{"name": str, "distinguishedName": str|null, "created": datetime, "type": "SYSTEM"|"LDAP", "bitpos": int, "description": str|null}
- "created" is a raw Python datetime serialized by Flask's DefaultJSONProvider (no custom provider in OTS — verified by grep) → RFC-1123/http_date string, e.g. "Thu, 27 Nov 2025 10:15:32 GMT". NOT ISO8601.
- Column default for created is evaluated once at import time (Group.py:40-42), so groups created in one server process share one timestamp.
- bitpos is an INTEGER here. Assigned at construction: Group.__init__ (Group.py:33-35) calls get_next_bitpos (Group.py:68-77): max existing bitpos + 1, or 3 if table empty (__ANON__ is 2).

## Group.to_json() (Group.py:95-101) — used by GET /api/groups and GET /api/groups/all
Group.serialize() plus: "id": int, and "bitpos" OVERWRITTEN with the binary-string representation "{0:b}".format(bitpos) → bitpos 3 → "11", 4 → "100" (a STRING). Example:
{"name": "Blue Team", "distinguishedName": null, "created": "Thu, 27 Nov 2025 10:15:32 GMT", "type": "SYSTEM", "bitpos": "11", "description": "Blue team channel", "id": 2}

## GroupUser (opentakserver/models/GroupUser.py) — membership row, composite PK (user_id, group_id, direction) (lines 13-15), enabled default True (line 16)
GroupUser.to_json() (lines 38-44): {"username": str, "group_name": str, "direction": "IN"|"OUT", "active": bool}
Direction semantics (Group.py:19-21): IN = write (EUD publishes into the group), OUT = read (EUD receives from the group).

## Relation to /api/me (ots_api/api.py:389-396)
GET /api/me returns jsonify(current_user.to_json()); User.serialize() (models/user.py:33-49) contains "groups": [group.serialize() ...] (user.py:47) — i.e. Group.serialize(), NOT to_json(): no "id" key, bitpos is an int, and the same group appears ONCE PER MEMBERSHIP ROW (a user with IN+OUT rows sees the group twice; SQLAlchemy secondary-join lazy load does not dedupe). It also contains "group_memberships": [GroupUser.to_json() ...] (user.py:48). So /api/me group serialization differs from /api/groups (int vs binary-string bitpos, no id).

## Pagination wrapper (ots_api/api.py:56-117), used by GET /api/groups
Query params read: page (default 1), per_page (default 10) — api.py:58-59; non-integer → 400 {"success": false, "error": "Invalid page or per_page number"} (api.py:60-65, literal English, not gettext). sort_by + sort_direction (api.py:69-84): sort_by must be a model attribute, string columns sorted case-insensitively, sort_direction=="desc" for descending else ascending; invalid sort_by → 400 {"success": false, "error": "Invalid sort column: <sort_by>"} (api.py:86-95). db.paginate with error_out default → page out of range / page<1 / per_page<1 → 404 werkzeug HTML page (no JSON, no custom error handler in OTS). Success body (api.py:101-117):
{"results": [<item.to_json()>...], "total_pages": int, "current_page": int (requested page), "per_page": int, "total": int (total row count)}
Duplicate dicts are filtered from results (api.py:110-113) — no-op for groups.

## Flask-Security-Too 5.8.3 auth (portal sends token as ?auth_token=<token> on every call — portal app/ots.py:71-72)
Token extraction (/tmp/fst/flask_security/core.py:715-748, config keys core.py:292-293): precedence = JSON-body key "auth_token" (if request body is a JSON dict) > query arg "auth_token" > header "Authentication-Token". Invalid/expired token or inactive user → treated as anonymous.
- roles_required("administrator") (fst decorators.py:484-512): NO separate authn check — anonymous AND non-admin both get _unauthz_handler → when client wants JSON (request Content-Type json OR Accept best-match application/json; fst utils.py:1282-1297): HTTP 403, Content-Type application/json, body EXACTLY {"meta": {"code": 403}, "response": {"errors": ["You do not have permission to view this resource."]}} (decorators.py:121-126, message core.py:418, json_error_response utils.py:1301-1341 — "field_errors" key is ABSENT because only a string error is passed, render wrapper views.py:151-158). Non-JSON clients: abort(403) HTML (UNAUTHORIZED_VIEW is None).
- auth_required() (decorators.py:301+; methods default session+token, core.py:322): missing/invalid auth → 401 {"meta": {"code": 401}, "response": {"errors": ["You must sign in to view this resource."]}} (decorators.py:52-71, message core.py:419-421) when JSON wanted; otherwise 302 redirect to /api/login?next=... (SECURITY_URL_PREFIX="/api", defaultconfig.py:214).
Error strings are flask-babel-localized via session["language"] or Accept-Language (app.py:91-94); English shown here is the default/msgid.

## bleach.clean mutation
bleach.clean HTML-escapes stored/compared values: "&"→"&amp;", "<"→"&lt;", ">"→"&gt;" and strips disallowed tags. POST /api/groups stores the MUTATED name/description (group_api.py:283-288). GET filters (api.py:51), GET members name (group_api.py:136), DELETE group_name (427), DELETE members username/group_name/direction (188-190) are bleached before comparison — symmetric with stored values. PUT /api/groups does NOT bleach (349-351), so a group created as "A&B" (stored "A&amp;B") is NOT found by PUT with group_name "A&B".

## LDAP gate
Every endpoint except parts of /api/groups/all first checks app.config["OTS_ENABLE_LDAP"] (default False, defaultconfig.py:96) and returns 400 {"success": false, "error": "<LDAP message>"} if true. Messages differ per endpoint (see each).

## flask_babel gettext quirk
gettext(msgid) with NO kwargs returns the msgid verbatim, placeholders unsubstituted — exploited by a bug in DELETE /api/groups/members (see below).


### Audit pass (CORRECTIONS — these OVERRIDE the text above where they conflict)

Audit result: the contract is ~98% correct. Every key set, status code, param name, and error body was re-verified against /Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/blueprints/ots_api/group_api.py, opentakserver/blueprints/ots_api/api.py, opentakserver/models/Group.py, opentakserver/models/GroupUser.py, opentakserver/models/user.py (serialize lines 33-49 confirmed), opentakserver/defaultconfig.py (lines 53-55, 96, 107, 214 confirmed), /tmp/fst/flask_security (core.py:292-293 token keys, core.py:715-748 _request_loader precedence JSON-body > query > header, decorators.py default_unauthn/unauthz handlers, core.py:418-421 messages, utils.py:1282/1301 want_json + json_error_response with field_errors absent for string errors, views.py:151-157 {meta:{code},response} wrapper), and the portal at /Users/matthew/projects/A-STSC/opentak-onboarding-portal/app/ots.py (lines 71-72 auth_token param; get_groups sends page_size — confirmed server reads per_page; create/delete/members/add/remove payloads all match the contract). Confirmed correct, among others: Group.to_json() binary-string bitpos; Group.serialize() int bitpos + no id; created column default evaluated at import time (Group.py:40-42); get_next_bitpos max+1/else 3; GET /api/groups/members key set {username, direction, active} with NO group_name key and non-gettext literal errors (lines 134, 139); the byte-exact 404 bug body {"success": false, "error": "Group %(group_name)s not found"} at group_api.py:217 (gettext without kwargs); DELETE members commit-before-RabbitMQ at 220-239 with queue_unbind(exchange="groups", queue=eud.uid, routing_key="<group_name>.<direction>"); DELETE /api/groups raw (un-bleached) args value in 404/500 messages (443, 463); PUT append-only per-iteration validation with IntegrityError rollback (399-403); pagination wrapper keys {results, total_pages, current_page, per_page, total} and the literal non-gettext "Invalid page or per_page number" (api.py:58-65) vs gettext-substituted "Invalid sort column: <sort_by>" (api.py:85-96); ?active= AttributeError 500 (group_api.py:53, Group has no active attr).

CORRECTIONS (3):

1. GET /api/groups/all, LDAP mode — SCOPE WRONG/INCOMPLETE. The contract says the array is "built from LDAP groups whose cn starts with OTS_LDAP_GROUP_PREFIX". Actually it is built ONLY from the CURRENT USER's LDAP groups: ldap_manager.get_user_groups(current_user.username) (group_api.py:70). Also both the prefix match and the _read/_write suffix exclusion are CASE-INSENSITIVE (group["cn"].lower().startswith(prefix.lower()), .lower().endswith("_read"/"_write"), group_api.py:72-76). A C# port following the contract as written would return all server groups and do case-sensitive matching. Additionally (minor): every transient Group in that loop gets the SAME bitpos, because each Group() constructor re-runs get_next_bitpos() against an unchanged DB.

2. POST /api/groups — MISSING ERROR PATH. If the JSON body contains "name": null (key present, value null), bleach.clean(None) at group_api.py:283 raises TypeError OUTSIDE the try block (try starts at 292) → unhandled 500 HTML, NOT the 400 "Missing name" and NOT the JSON 500 "Failed to add..." body. Same for "description": null at line 284-288. The contract's 400 "Missing name" fires only when the KEY is absent (line 280 checks key membership only).

3. PUT /api/groups — MISSING ERROR PATHS. (a) Non-JSON Content-Type → werkzeug 415 HTML and malformed JSON → 400 HTML (request.json at group_api.py:349), same class of behavior the contract documents for POST but omits for PUT; a JSON array body → AttributeError (.get on list) → 500 HTML. (b) If "users" is a JSON string instead of a list (e.g. "users": "alice"), the null-check passes and the for-loop iterates CHARACTERS, typically yielding 400 {"success": false, "error": "User a does not exist"}; if "users" is a number → TypeError → unhandled 500 HTML.

Trivial citation nits (no behavioral impact): /api/me handler is at ots_api/api.py:388-395 (contract says 389-396); PUT direction check is group_api.py:364 and reads at 349-351 as stated; all other cited line numbers in group_api.py/Group.py/GroupUser.py are accurate. The sharedShapes claims about /api/me (Group.serialize per membership row with duplicates via the secondary-join list collection, group_memberships via GroupUser.to_json) are confirmed against models/user.py:47-48; note /api/me's to_json() additionally appends a "token" key (user.py:52-55), which is outside this group's scope but worth not losing.


---

## Group: qr-mesh-trust

_QR strings (ATAK/iTAK enrollment tokens), Meshtastic channels, truststore download_


### `POST /api/atak_qr_string`

**Auth:** @auth_required() (token or session), no role decorator — token_api.py:83-84. Any authenticated user may create a token for THEMSELVES; creating for another username requires has_role('administrator') checked in-handler (token_api.py:99-106). Missing/invalid auth → 401 Flask-Security JSON body (see sharedShapes). Blueprint registered with no URL prefix (blueprints/ots_api/__init__.py:43, app.py:329/378).


**Request:** JSON body (Content-Type must be application/json; otherwise request.json raises UnsupportedMediaType which the blanket except converts to 400 {"success": false, "error": "415 Unsupported Media Type: Did not attempt to load JSON data because the request Content-Type was not 'application/json'."}). Fields (token_api.py:98-141): username (optional str; default current_user.username; NOT bleached); exp (optional, int(value) — epoch seconds; if > 2147483647 treated as milliseconds and divided by 1000 using TRUE division, so e.g. 1764260510500 → 1764260510.5 stored as float, token_api.py:115-122); nbf (optional, same int()/ms-division rule, token_api.py:124-128); max (optional; int() conversion, ValueError silently IGNORED, only set when > 0, token_api.py:130-136); disabled (optional, ANY JSON value stored as-is; if the key is ABSENT, token.disabled is explicitly set to None/NULL — overwriting any previous value, token_api.py:139-141). Non-int exp/nbf (e.g. "abc") raises ValueError → caught by except BaseException → 400 {"success": false, "error": "invalid literal for int() with base 10: 'abc'"} (token_api.py:157-160).


**Success:** 200, application/json (jsonify). Body = Token.to_json(hash=False) (all 7 keys, see sharedShapes) + "success": true + "disabled": <stored value or null> + "qr_string": f"tak://com.atakmap.app/enroll?host={urlparse(request.url_root).hostname}:{OTS_SSL_STREAMING_PORT}&username={username}&token={RS256 JWT}" (token_api.py:147-155; hostname comes from the request's Host header; OTS_SSL_STREAMING_PORT default 8089, defaultconfig.py:47; note the host= query value itself contains ":8089"; JWT signed with {OTS_CA_FOLDER}/certs/opentakserver/opentakserver.nopass.key per Token.py:86-96; there are NO OTS_ENROLLMENT_* config keys — composition is purely Host header + OTS_SSL_STREAMING_PORT). Example: {"sub": "jdoe", "iat": 1764252000, "iss": "OpenTAKServer", "aud": "OpenTAKServer", "max": 5, "nbf": null, "exp": 1795788000, "success": true, "disabled": null, "qr_string": "tak://com.atakmap.app/enroll?host=tak.example.com:8089&username=jdoe&token=eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJqZG9lIiwiaWF0IjoxNzY0MjUyMDAwLCJpc3MiOiJPcGVuVEFLU2VydmVyIiwiYXVkIjoiT3BlblRBS1NlcnZlciIsIm1heCI6NSwiZXhwIjoxNzk1Nzg4MDAwfQ.<sig>"}


**Errors:** 401 {"success": false, "error": "Cannot generate QR for another user"} — username differs from current user and caller lacks administrator role (token_api.py:99-100). 404 {"success": false, "error": "No such user: <username>"} — admin targeted a nonexistent user (token_api.py:104-106). 400 {"success": false, "error": "<str(exception)>"} — any other exception incl. bad exp/nbf, non-JSON content type, missing signing key file (token_api.py:157-160). 401 Flask-Security JSON when unauthenticated (sharedShapes).


**Side effects:** UPSERT into tokens table: at most one row per username (unique constraint, Token.py:21-23). Existing row is reused/updated; new rows get creation = int(time.time()) (token_api.py:108-113). token_hash recomputed as sha256(json.dumps(to_json(hash=True))) (token_api.py:142, Token.py:53-64) — this hash is what Marti certificate-enrollment token verification matches against (Token.py:98-149, which also increments total_uses per successful verify and enforces disabled/max). Omitting "disabled" NULLs the disabled flag on an existing token (re-enabling a disabled token). total_uses is NOT reset.


### `GET /api/atak_qr_string`

**Auth:** @auth_required() (token or session), no role decorator — token_api.py:163-164. Non-admins always get their own token; the username query param is honored ONLY for administrators (token_api.py:174-177). Unauthenticated → 401 Flask-Security JSON (sharedShapes).


**Request:** Query param: username (optional; used only when caller has administrator role, otherwise silently ignored and current_user.username is used; not bleached). No body.


**Success:** 200, application/json. Body = Token.to_json(hash=False) + "success": true + "disabled": <bool|null> + "total_uses": <int> + "qr_string": same composition as POST (token_api.py:181-192: f"tak://com.atakmap.app/enroll?host={Host-header hostname}:{OTS_SSL_STREAMING_PORT}&username={token.username}&token={freshly re-generated RS256 JWT}"). Example: {"sub": "jdoe", "iat": 1764252000, "iss": "OpenTAKServer", "aud": "OpenTAKServer", "max": 5, "nbf": null, "exp": 1795788000, "success": true, "disabled": false, "total_uses": 2, "qr_string": "tak://com.atakmap.app/enroll?host=tak.example.com:8089&username=jdoe&token=eyJhbGciOiJSUzI1NiIs...<sig>"}


**Errors:** 404 {"success": false, "error": "No token found for <username>"} when no row exists (token_api.py:193-202; gettext format "No token found for %(username)s"). No try/except: unexpected failures (e.g. missing signing key) → plain Flask 500. 401 Flask-Security JSON when unauthenticated.


**Side effects:** None (read-only; JWT is regenerated deterministically from stored claims, no DB write).


### `DELETE /api/atak_qr_string`

**Auth:** @auth_required() (token or session), no role decorator — token_api.py:205-206. username query param honored only for administrators (token_api.py:215-218); everyone else deletes their own token.


**Request:** Query param: username (optional, admin-only, not bleached). No body.


**Success:** 200, application/json: {"success": true} — returned even when no matching token existed (token_api.py:220-223).


**Errors:** 500 {"success": false, "error": "Failed to delete token: <str(e)>"} on any exception (token_api.py:224-232; gettext "Failed to delete token: %(e)s"). 401 Flask-Security JSON when unauthenticated.


**Side effects:** DELETE FROM tokens WHERE username = <target> (token_api.py:220). Invalidates ATAK QR enrollment for that user (Token.verify_token will no longer find the hash).


### `GET /api/itak_qr_string`

**Auth:** @auth_required() (token or session), no role decorator — api.py:609-610. Unauthenticated → 401 Flask-Security JSON (sharedShapes).


**Request:** No parameters are read.


**Success:** 200. Returns a bare Python string so Flask sets Content-Type: text/html; charset=utf-8 (NOT text/plain, NOT JSON). Body is exactly "OpenTAKServer_{hostname},{hostname},{port},SSL" where hostname = urlparse(request.url_root).hostname (the request Host header, no port) and port = OTS_SSL_STREAMING_PORT (default 8089, defaultconfig.py:47) — api.py:616-617. Literal example: OpenTAKServer_tak.example.com,tak.example.com,8089,SSL


**Errors:** Only the shared 401 (unauthenticated). No handler-level error paths.


**Side effects:** None.


### `POST /api/meshtastic/channel`

**Auth:** @auth_required() (token or session), no role requirement — meshtastic_api.py:21-22.


**Request:** JSON body, two mutually exclusive modes (meshtastic_api.py:28-92). MODE A — "url" present and truthy: fragment = url.split('#')[-1], bleach.clean'd, then '==' padding appended and base64.urlsafe_b64decode'd into a meshtastic ChannelSet protobuf (meshtastic_api.py:30-33); parse failure → 400 {"success": false, "error": "<str(e)>"}. MODE B — build from fields (all passed through bleach.clean where noted): modem_preset (REQUIRED truthy; bleached str; must be a protobuf enum LABEL like "LONG_FAST"/"MEDIUM_SLOW" — verified: python protobuf accepts label strings, numeric strings raise ValueError 'unknown enum label', absent/falsy assigns None → TypeError; all → 400), lora_region (REQUIRED truthy; bleached label str: "UNSET","US","EU_433","EU_868","CN","JP","ANZ","KR","TW","RU","IN","NZ_865","TH","LORA_24","UA_433","UA_868","MY_433","MY_919","SG_923"), lora_hop_limit (REQUIRED truthy int), lora_tx_enabled (REQUIRED bool; null/absent → TypeError → 400; false accepted), lora_tx_power (REQUIRED truthy int), lora_sx126x_rx_boosted_gain (REQUIRED bool non-null), psk (optional; bleached urlsafe-base64 str decoded to bytes; absent/falsy → empty bytes = unencrypted; invalid base64 → 400), name (REQUIRED truthy; bleached str), uplink_enabled (REQUIRED bool non-null), downlink_enabled (REQUIRED bool non-null), position_precision (REQUIRED truthy int; 0 or absent → None assignment → TypeError → 400). lora_config.use_preset is forced to true (meshtastic_api.py:65). Any exception in Mode B → 400 {"success": false, "error": "<str(e)>"} (meshtastic_api.py:87-90).


**Success:** 200, application/json: {"success": true, "url": "<canonical URL of the LAST channel processed>"} (meshtastic_api.py:145). URL CANONICALIZATION (meshtastic_api.py:95-103): the submitted URL is NEVER stored verbatim — for EACH ChannelSettings in the parsed set, a new single-channel ChannelSet is built (lora_config copied + that one channel) and url = "https://meshtastic.org/e/#" + base64.urlsafe_b64encode(single_set.SerializeToString()) WITH '=' padding retained (verified live: e.g. https://meshtastic.org/e/#CiESENTxuzogKQdZ8Lz_q89OaQEaBUNoYW4yKAEwAToCCBASDAgBOANAA0gBUB5oAQ==). A multi-channel URL therefore yields one DB row per channel, each with its own distinct canonical URL; the response's "url" is only the last one.


**Errors:** 400 {"success": false, "error": "<str(e)>"} for: URL parse failure (meshtastic_api.py:36-39), field-build failure (87-90), non-IntegrityError DB failure (140-143). Duplicate canonical URL (IntegrityError) is silently SKIPPED via continue — still ends in 200 success (136-139). Degenerate case: a valid URL whose ChannelSet has zero channels → loop never runs → UnboundLocalError on `url` → uncaught → Flask 500. 401 Flask-Security JSON when unauthenticated.


**Side effects:** One meshtastic_channels row inserted per channel (meshtastic_api.py:113-135): psk stored as base64.urlsafe_b64encode(raw).decode('ascii') (empty psk → stored "" → serialized as null), name, uplink_enabled, downlink_enabled, position_precision (int), lora_region (raw protobuf enum INT), lora_hop_limit, lora_tx_enabled, lora_tx_power, lora_sx126x_rx_boosted_gain, modem_preset (raw INT), url (canonical, unique). In-memory: every downlink_enabled channel whose name isn't already present is added to app.config['OTS_MESHTASTIC_DOWNLINK_CHANNELS'][name] = psk-bytes (meshtastic_api.py:105-111) — the Meshtastic controller converts that config value from the defaultconfig list [] (defaultconfig.py:154) to a dict at startup (controllers/meshtastic_controller.py:65-72); if the controller never ran, the dict-style assignment on a list raises uncaught TypeError → 500 (the block is OUTSIDE save_channel's try).


### `GET /api/meshtastic/channel`

**Auth:** @auth_required() (token or session), no role requirement — meshtastic_api.py:148-149.


**Request:** Optional query params: id, name, url — exact-equality filters, each bleach.clean'd first (meshtastic_api.py:151-154 via search(), api.py:48-53; note a url containing '&' etc. would be mutated by bleach and never match, but canonical Meshtastic URLs are bleach-safe); plus pagination params page (default 1), per_page (default 10), sort_by, sort_direction (see sharedShapes).


**Success:** 200, application/json, paginate wrapper (api.py:101-117) with results = MeshtasticChannel.to_json() rows (labels, not ints — see sharedShapes). Literal example: {"results": [{"psk": "1PG7OiApB1nwvP-rz05pAQ==", "name": "LongFast", "uplink_enabled": true, "downlink_enabled": true, "position_precision": 32, "lora_region": "US", "lora_hop_limit": 3, "lora_tx_enabled": true, "lora_tx_power": 30, "lora_sx126x_rx_boosted_gain": true, "modem_preset": "LONG_FAST", "url": "https://meshtastic.org/e/#CiESENTxuzogKQdZ8Lz_q89OaQEaBUNoYW4yKAEwAToCCBASDAgBOANAA0gBUB5oAQ=="}], "total_pages": 1, "current_page": 1, "per_page": 10, "total": 1}. psk is null for unencrypted channels.


**Errors:** 400 {"success": false, "error": "Invalid page or per_page number"} (non-int page/per_page, api.py:60-65); 400 {"success": false, "error": "Invalid sort column: <sort_by>"} (api.py:85-96); plain Flask 404 (HTML) when page is out of range (db.paginate error_out). 401 Flask-Security JSON when unauthenticated.


**Side effects:** None.


### `DELETE /api/meshtastic/channel`

**Auth:** @auth_required() (token or session), no role requirement — meshtastic_api.py:159-160.


**Request:** REQUIRED query param: url (the channel's stored canonical URL). Missing → 400 {"success": false, "error": "Please provide the URL of the channel to delete"} (meshtastic_api.py:162-171). Value is bleach.clean'd before lookup (meshtastic_api.py:173) — remember '+' is not in the urlsafe alphabet, canonical URLs match unchanged, but note '#' and the fragment MUST be sent percent-encoded or the query parser truncates it.


**Success:** 200, application/json: {"success": true} (meshtastic_api.py:188).


**Errors:** 400 missing-url (above). 400 {"success": false, "error": "<str(e)>"} on any exception (meshtastic_api.py:183-186) — including url-not-found, where db.session.delete(None) raises UnmappedInstanceError so the body is literally {"success": false, "error": "Class 'builtins.NoneType' is not mapped; was a class (builtins.NoneType) supplied where an instance was required?"}. 401 Flask-Security JSON when unauthenticated.


**Side effects:** Row deleted from meshtastic_channels; if channel.name is a key in app.config['OTS_MESHTASTIC_DOWNLINK_CHANNELS'] it is popped (meshtastic_api.py:180-181), stopping downlink publishing for that channel.


### `GET /api/meshtastic/generate_psk`

**Auth:** @auth_required() (token or session), no role requirement — meshtastic_api.py:191-192.


**Request:** No parameters.


**Success:** 200, application/json: {"success": true, "psk": "<base64.urlsafe_b64encode(os.urandom(32))>"} — a 44-character urlsafe-base64 string (alphabet A-Za-z0-9-_) ending in '=' (meshtastic_api.py:193-197). Example: {"success": true, "psk": "Yc2zA6qGgtDtjdLSe3DlePCvcKr1gkBEHhDCMlanY1M="}.


**Errors:** Only the shared 401 (unauthenticated).


**Side effects:** None (value is not stored; client echoes it back in POST /api/meshtastic/channel psk).


### `GET /api/truststore`

**Auth:** NO authentication — the route has no decorator and the docstring says "Downloads the server's truststore with no authentication required" (api.py:538-540). Safe for the portal to link a plain browser to.


**Request:** No parameters. Hostname for the download filename comes from the request's Host header (urlparse(request.url_root).hostname, api.py:541).


**Success:** 200. Raw binary PKCS#12 file (NOT a zip, NOT JSON): serves {OTS_CA_FOLDER}/truststore-root.p12 (OTS_CA_FOLDER default {OTS_DATA_FOLDER}/ca, defaultconfig.py:76) via send_from_directory with as_attachment=True and download_name=f"truststore_root_{hostname}.p12" (api.py:541-547). Headers: Content-Type: application/x-pkcs12 (guessed from the .p12 download_name by Python mimetypes); Content-Disposition: attachment; filename=truststore_root_tak.example.com.p12 (werkzeug adds filename* RFC2231 form only for non-ASCII hostnames); plus werkzeug send_file conditional headers (Content-Length, Last-Modified, ETag, Cache-Control: no-cache, Accept-Ranges: bytes; supports If-None-Match → 304 and Range → 206). The file itself is the CA truststore PKCS#12 produced at CA creation (certificate_authority.py:73-90), conventionally passphrase "atakatak".


**Errors:** Standard Flask/werkzeug 404 (HTML NotFound page, not JSON) if truststore-root.p12 does not exist in OTS_CA_FOLDER.


**Side effects:** None.


### Shared shapes (qr-mesh-trust)

AUTH / FLASK-SECURITY-TOO 5.8.3 SHARED BEHAVIOR
- All endpoints below except GET /api/truststore use bare @auth_required() (no roles decorator anywhere in this group). With no args, mechanisms = SECURITY_API_ENABLED_METHODS default ["session","token"] (/tmp/fst/flask_security/core.py:322); tried in order token, session (decorators.py:335-336).
- Token extraction (_request_loader, /tmp/fst/flask_security/core.py:715-731): token = query param "auth_token" (TOKEN_AUTHENTICATION_KEY, core.py:292) OR header "Authentication-Token" (TOKEN_AUTHENTICATION_HEADER, core.py:293); query param wins over header; if the request body is a JSON dict, a top-level "auth_token" key in the body overrides both. This is the Flask-Security session auth token, NOT the OTS enrollment JWT.
- Missing/invalid auth, JSON-wanting client (Accept: application/json or JSON content-type) → HTTP 401, Content-Type: application/json, body EXACTLY: {"meta": {"code": 401}, "response": {"errors": ["You must sign in to view this resource."]}} — message from core.py:418-422 ("UNAUTHENTICATED"), built by default_unauthn_handler (decorators.py:52-71) via json_error_response (utils.py:1301-1341; "field_errors" key is ABSENT because only a string error is passed) wrapped by default_render_json (views.py:151-158: {"meta":{"code":<code>},"response":<payload>}). Non-JSON clients get a 302 redirect to the login view instead.
- 403 unauthz shape (not triggered by any endpoint in this group, role checks here are hand-rolled in handlers): {"meta": {"code": 403}, "response": {"errors": ["You do not have permission to view this resource."]}} (decorators.py:121-125, core.py:418).
- CSRF: SECURITY_CSRF_PROTECT_MECHANISMS=["session","basic"] (defaultconfig.py:229), cookie name XSRF-TOKEN (defaultconfig.py:208). Session-authenticated POST/DELETE need X-XSRF-TOKEN header; token-authenticated requests skip CSRF.

Token.to_json(hash=False) — /Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/models/Token.py:34-51. With hash=False (both API call sites) ALL 7 keys are always present: {"sub": <username str>, "iat": <creation int epoch-secs>, "iss": "OpenTAKServer", "aud": "OpenTAKServer", "max": <int|null>, "nbf": <int|null (may be float, see POST)>, "exp": <int|null (may be float)>}. With hash=True (used only for token_hash computation, Token.py:60) max/nbf/exp are included only when truthy; token_hash = sha256 hexdigest of json.dumps(to_json(True)) with Python default separators (", ", ": ") and insertion order sub,iat,iss,aud[,max][,nbf][,exp] (Token.py:53-64). Token.generate_token() (Token.py:66-96): JWT RS256 signed with {OTS_CA_FOLDER}/certs/opentakserver/opentakserver.nopass.key, claims sub/iat/iss/aud always + max/nbf/exp only when truthy.

MeshtasticChannel.to_json() — /Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/models/Meshtastic.py:45-115. Keys (all always present): {"psk": <urlsafe-b64 str WITH '=' padding, or null when stored psk is empty/'' (line 103: self.psk if self.psk else None)>, "name": str, "uplink_enabled": bool, "downlink_enabled": bool, "position_precision": int, "lora_region": <STRING label>, "lora_hop_limit": int, "lora_tx_enabled": bool, "lora_tx_power": int, "lora_sx126x_rx_boosted_gain": bool, "modem_preset": <STRING label>, "url": str}. modem_preset int→label map (Meshtastic.py:46-62): 0→"LONG_FAST" (also any unmapped value), 1→"LONG_SLOW", 2→"VERY_LONG_SLOW", 3→"MEDIUM_SLOW", 4→"MEDIUM_FAST", 5→"SHORT_SLOW", 6→"SHORT_FAST", 7→"LONG_MODERATE", 8→"SHORT_TURBO". lora_region int→label map (Meshtastic.py:64-100): 0/default→"UNSET", 1→"US", 2→"EU_433", 3→"EU_868", 4→"CN", 5→"JP", 6→"ANZ", 7→"KR", 8→"TW", 9→"RU", 10→"IN", 11→"NZ_865", 12→"TH", 13→"LORA_24", 14→"UA_433", 15→"UA_868", 16→"MY_433", 17→"MY_919", 18→"SG_923". (serialize() at Meshtastic.py:29-43 returns raw ints instead, but is NOT used by these endpoints.)

paginate wrapper — /Users/matthew/projects/A-STSC/OpenTAKServer/opentakserver/blueprints/ots_api/api.py:56-117: reads query params page (default 1), per_page (default 10), sort_by, sort_direction ("desc" → descending, anything else ascending; string columns sorted case-insensitively via lower()). Non-int page/per_page → 400 {"success": false, "error": "Invalid page or per_page number"} (api.py:60-65). Bad sort_by attr → 400 {"success": false, "error": "Invalid sort column: <sort_by>"} (api.py:85-96). db.paginate uses Flask-SQLAlchemy defaults (error_out=True): page<1, per_page<1, or page past the last non-empty page → plain Flask 404 (HTML, not JSON). Success body: {"results": [<row.to_json()>...de-duplicated], "total_pages": <int>, "current_page": <int page>, "per_page": <int>, "total": <int>}. search() helper (api.py:48-53): exact equality match on query param after bleach.clean.

bleach.clean note: escapes &→&amp;, <→&lt;, >→&gt; and strips disallowed HTML tags; the cleaned (mutated) value is what gets compared/stored. urlsafe base64 alphabets (A-Za-z0-9-_=) are unaffected.


### Audit pass (CORRECTIONS — these OVERRIDE the text above where they conflict)

AUDIT RESULT: Contract is substantially correct. Verified against /Users/matthew/projects/A-STSC/OpenTAKServer source (token_api.py, meshtastic_api.py, api.py, models/Token.py, models/Meshtastic.py, defaultconfig.py, controllers/meshtastic_controller.py) and Flask-Security-Too 5.8.3 at /tmp/fst (core.py:292-293/322/418-422, decorators.py:52-71/121-125/335-336, utils.py:1301+, views.py:151-158 — all shared-shape claims CONFIRMED, including auth_token body-overrides-header-and-query precedence in _request_loader, the exact 401 body, Token.to_json 7-key set, ms true-division float behavior, disabled-NULLed-when-absent, Meshtastic label maps, paginate param names/keys/error bodies, itak text/html string format, generate_psk, truststore headers incl. application/x-pkcs12 verified via Python mimetypes). THREE CORRECTIONS:

1. [WRONG EXACT ERROR BODY] DELETE /api/meshtastic/channel, url-not-found case (meshtastic_api.py:176-186): db.session.delete(None) raises sqlalchemy UnmappedInstanceError whose str() is EXACTLY "Class 'builtins.NoneType' is not mapped" — WITHOUT the suffix "; was a class (builtins.NoneType) supplied where an instance was required?". That suffix is appended only when the object passed is itself a class (isinstance(obj, type)); None is not. Verified live on SQLAlchemy 2.0.x (project pins 2.0.55; message format identical). Correct body: 400 {"success": false, "error": "Class 'builtins.NoneType' is not mapped"}.

2. [MISSING ERROR PATH] POST /api/meshtastic/channel: request.json is first dereferenced at meshtastic_api.py:28 OUTSIDE any try block. A request without Content-Type: application/json raises werkzeug UnsupportedMediaType uncaught → standard Flask 415 HTML error page (text/html), NOT a 400 JSON body — unlike POST /api/atak_qr_string where the same exception is caught and becomes 400 JSON. (OTS registers no custom Flask error handlers — grep confirms none.) Additionally, a JSON body that is valid JSON but not an object (e.g. a top-level array) → AttributeError on .keys() at line 28, uncaught → plain Flask 500 (HTML).

3. [COMPLETENESS, POST /api/atak_qr_string side effects] When updating an EXISTING token row, absent exp/nbf leave the previously stored expiration/not_before untouched, and absent-or-nonpositive-or-non-int max leaves the previous max_uses untouched (token_api.py:115-136 only assign when truthy/valid) — only "disabled" is forcibly reset to NULL when absent (line 139-141, which the contract does state). A C# reimplementation must NOT clear exp/nbf/max on omission.

Trivial citation nit (no behavioral impact): the no-URL-prefix registration is blueprints/ots_api/__init__.py:26 (ots_api = Blueprint("ots_api", __name__), no url_prefix) plus app.py:329/378; __init__.py:43 is merely where token_api_blueprint is registered into ots_api. Everything else in the contract — key sets, status codes, param names (page/per_page/sort_by/sort_direction, username, url, id, name), casing (all snake_case as emitted), 401/404/400/500 bodies, QR string composition, URL canonicalization, IntegrityError-skip-continue→200, UnboundLocalError-on-empty-ChannelSet→500, downlink dict TypeError→500 when controller never ran, DELETE atak 500 body, GET atak total_uses key — verified correct as written.


---

## Group: eud-certificates

_core: GET /api/eud, GET /api/certificate, POST /api/certificate + the EUD↔user↔certificate data-model bindings. All paths relative to /Users/matthew/projects/A-STSC/OpenTAKServer. Shared machinery (401/403 envelopes, token transport, pagination wrapper, search()/bleach, HTTP-date rendering, JSON key sorting) is as documented in "Shared shapes (me-status-users)" and is only summarized here where this group deviates._


### `GET /api/eud`

**Auth:** `@auth_required()` with no args (blueprints/ots_api/api.py:506-507) — token (Authentication-Token header / auth_token query param / auth_token JSON-body key) or session cookie; ANY authenticated active user, no role requirement. Failure → shared 401 `{"meta":{"code":401},"response":{"errors":["You must sign in to view this resource."]}}` (JSON clients) / 302 to /api/login (HTML clients). CRITICAL: there is NO per-user filtering — admins and non-admins get the IDENTICAL result set; the list is ALL EUDs on the server, never restricted to the caller's own EUDs (api.py:506-535 reads `current_user` nowhere).

**Request:** Query params, all optional (api.py:509-535):
- `all`: ANY non-empty value (even "0"/"false") short-circuits BEFORE pagination (api.py:518-524): returns a plain JSON ARRAY (no pagination wrapper) of `{"callsign": str, "uid": str}` (keys alphabetical) for every EUD where BOTH uid AND callsign are truthy (rows with null/empty callsign are silently dropped, api.py:522-523). page/per_page/sort/filters are all ignored in this mode. `?all=` (empty value) is falsy → normal mode.
- `callsign`: bleach.clean()ed, EXACT equality on EUD.callsign (api.py:531 → search() api.py:48-53).
- `uid`: bleach.clean()ed, EXACT equality on EUD.uid (api.py:532).
- `username`: if the key is PRESENT at all, an INNER JOIN `User ON User.id == EUD.user_id` is added (api.py:528-529), then exact-equality filter User.username == bleach.clean(value) (api.py:533). QUIRK: `?username=` with an EMPTY value still adds the inner join but no WHERE (search() skips falsy values) → unowned EUDs (user_id NULL) are excluded from results in that case.
- `page` (default 1), `per_page` (default 10), `sort_by`, `sort_direction` — shared paginate(), model=EUD passed (api.py:535), so sort_by must be an EUD attribute (uid, callsign, device, os, platform, version, phone_number, last_event_time, last_status, user_id, team_id, team_role, meshtastic_id, meshtastic_macaddr, last_meshtastic_publish, id); string columns sorted case-insensitively via lower() (api.py:71-84). `sort_by=username` is NOT valid (User attr, not EUD) → 400.

**Success:** 200 application/json. Normal mode: pagination wrapper `{"results":[EUD.to_json()...],"total_pages":N,"current_page":N,"per_page":N,"total":N}` (api.py:101-117). Each row is EUD.to_json() — NOT serialize() (paginate calls row.to_json(), api.py:110-113) — exactly 16 keys (models/EUD.py:71-98):
- `uid` str; `callsign` str|null; `device` str|null; `os` str|null; `platform` str|null (e.g. "ATAK-CIV"); `version` str|null; `phone_number` int|null;
- `last_event_time`: str|null — ISO8601 with FOUR fractional digits + literal "Z": `iso8601_string_from_datetime()` = strftime("%Y-%m-%dT%H:%M:%S.%f")[:-2]+"Z" (functions.py:143-147), e.g. "2025-11-27T07:59:10.1234Z". NOT the HTTP-date format used by EUD.serialize() inside /api/me.
- `last_status`: str|null — literal "Connected" or "Disconnected" (see data-model section for producers).
- `username`: str|null — `self.user.username if self.user else None` (EUD.py:87), i.e. resolved through EUD.user_id → user row.
- `last_point`: ALWAYS null — hardcoded None with a perf comment (EUD.py:88).
- `team`: str|null — Team.name via team_id (EUD.py:89); `team_color`: str|null — Team.colors[name] hex lookup (EUD.py:90 → models/Team.py:20-39: Cyan #00FFFF, White #000000 (sic), Yellow #FFFF00, Orange #FFA500, Magenta #FF00FF, Red #FF0000, Maroon #800000, Purple #800080, Dark Blue #00008B, Blue #0000FF, Teal #008080, Green #00FF00, Dark Green #228B22, Brown #964B00, Gray #808080). A team name outside this dict raises KeyError → uncaught → werkzeug 500 HTML page (no custom error handler in app.py).
- `team_role`: str|null (e.g. "Team Member").
- `data_packages`: DataPackage.to_json(False) dict or null (EUD.py:92-96) — SINGLE OBJECT, not an array (relationship uselist=False, EUD.py:42-44; backed by data_packages.creator_uid FK → euds.uid; if several DPs name this EUD as creator, you get an arbitrary single one). Shape (models/DataPackage.py:52-67): `{"creator_uid":str|null,"eud":null` (include_eud=False → literal null)`,"expiration":str|null,"filename":str,"hash":str,"install_on_connection":bool|null,"install_on_enrollment":bool|null,"keywords":str|null,"mime_type":str,"size":int,"submission_time":"<ISO8601-4digit Z>","submission_user":<USERNAME string|null — user.username via relationship, NOT the int id>,"tool":str|null}`.
- `config_hash`: str|null — `self.certificate.data_package.hash` only when this EUD has a certificates row (eud_uid == uid) AND that row has data_package_id set (EUD.py:72-74,97). In practice almost always null: enrollment-created certs have eud_uid but no data_package; portal POST /api/certificate certs have a data_package but eud_uid is NULL (see below).
Literal example row: `{"callsign":"VIPER","config_hash":null,"data_packages":null,"device":"SAMSUNG SM-G998B","last_event_time":"2025-11-27T07:59:10.1234Z","last_point":null,"last_status":"Connected","os":"31","phone_number":null,"platform":"ATAK-CIV","team":"Cyan","team_color":"#00FFFF","team_role":"Team Member","uid":"ANDROID-123456","username":"alice","version":"5.1.0.19"}`
`all` mode example: `[{"callsign":"VIPER","uid":"ANDROID-123456"},{"callsign":"COBRA","uid":"S-1-5-21-..."}]`

**Errors:** shared 401 (unauthenticated); 400 `{"success": false, "error": "Invalid page or per_page number"}` (api.py:60-65); 400 `{"success": false, "error": "Invalid sort column: <sort_by>"}` (api.py:85-96, localized); 404 werkzeug HTML page for page<1/per_page<1/page past end (db.paginate error_out, api.py:98); 500 werkzeug HTML on Team-color KeyError (above).

**Side effects:** None. Read-only.


### `GET /api/certificate`

**Auth:** `@auth_required()` (api.py:283-285) — ANY authenticated user; NO admin requirement. Every user can list EVERY certificate row on the server (no per-user filter). Failure → shared 401.

**Request:** Query params, all optional (api.py:381-386):
- `callsign`: bleach.clean + EXACT equality on Certificate.callsign (api.py:383). Note portal-issued rows always have callsign NULL (below), so this only ever matches enrollment-created rows whose EUD had a callsign at enrollment time.
- `username`: bleach.clean + EXACT equality on Certificate.username (api.py:384). Only portal-issued rows have username set.
- `page`/`per_page`: shared defaults 1/10 with the shared 400 on non-integer.
- `sort_by`/`sort_direction`: SILENTLY IGNORED — paginate(query) is called WITHOUT a model (api.py:386), and the sort block is guarded by `if model:` (api.py:68). No 400 for bad sort_by on this endpoint; ordering is DB-default (effectively insertion/PK order).

**Success:** 200, pagination wrapper. Each row = Certificate.to_json() (models/Certificate.py:48-59) — EXACTLY 9 keys; `id`, `common_name`, `username`, `cert_password`, `csr`, `data_package_id` are NOT exposed (cert_password appears only in serialize(), Certificate.py:36-46, which no API uses):
- `callsign`: str|null
- `expiration_date`: str — ISO8601-4digit+"Z" via iso8601_string_from_datetime (Certificate.py:51). NOTE the stored value is naive LOCAL server time (datetime.today(), see POST) rendered with a false "Z".
- `server_address`: str — hostname of the request that created the row
- `server_port`: int — 8089 (OTS_SSL_STREAMING_PORT) for portal-issued rows, 8443 (OTS_MARTI_HTTPS_PORT) for enrollment rows (defaultconfig.py:47,39)
- `truststore_filename`: str — ABSOLUTE server-side path (leaks filesystem layout)
- `user_cert_filename`: str — absolute path (.p12 for portal rows, .pem for enrollment rows)
- `data_package_filename`: str|null, `data_package_hash`: str|null — from the linked DataPackage (Certificate.py:56-57); null for enrollment rows
- `eud_uid`: str|null — null for portal-issued rows, set for enrollment rows
Literal portal-issued row: `{"callsign":null,"data_package_filename":"alice_CONFIG.zip","data_package_hash":"3f2a…64hex","eud_uid":null,"expiration_date":"2035-11-24T14:03:22.1234Z","server_address":"ots.example.com","server_port":8089,"truststore_filename":"/home/ots/ots/ca/certs/opentakserver/truststore-root.p12","user_cert_filename":"/home/ots/ots/ca/certs/alice/alice.p12"}`
Literal enrollment row: `{"callsign":null,"data_package_filename":null,"data_package_hash":null,"eud_uid":"ANDROID-123456","expiration_date":"2035-11-24T14:03:22.1234Z","server_address":"ots.example.com","server_port":8443,"truststore_filename":"/home/ots/ots/ca/truststore-root.p12","user_cert_filename":"/home/ots/ots/ca/certs/alice/alice.pem"}`

**Errors:** shared 401; shared 400 invalid page/per_page; 404 HTML past-end page. (No sort_by 400 — see above.)

**Side effects:** None.


### `POST /api/certificate`

**Auth:** same `@auth_required()` as GET (api.py:283-285) — ANY authenticated user may issue a certificate FOR ANY EXISTING USERNAME (no admin gate, no self-only check).

**Request:** JSON body (Content-Type must be application/json — the handler touches `request.json` in the route-level `if` (api.py:286) OUTSIDE any try, so a non-JSON POST raises werkzeug UnsupportedMediaType → default 415 HTML error page, Flask 3.1.3, no custom handler):
- `username` (required): bleach.clean()ed (api.py:288); must match an existing user via datastore.find_user (api.py:296). The cleaned value is used for ALL filesystem paths and the cert CN.
- `uid` (optional): stored verbatim (NOT bleached) as DataPackage.creator_uid (api.py:323-325). It is a FK to euds.uid (DataPackage.py:20-22) — supplying a uid that is not an existing EUD causes an IntegrityError on FK-enforcing DBs, which is misreported as the "already exists" 400 below.
No query params read.

**Success:** 200 `{"success": true}` (api.py:375) — the issued material is NOT returned; clients fetch it via GET /api/certificate (data_package_hash) + the data-package download route.

**Errors (exact order):**
1. shared 401 unauthenticated.
2. 415 HTML (non-JSON body, above).
3. JSON body WITHOUT "username" key → 400 `{"success": false, "error": "Please specify a callsign"}` (api.py:379-380; message says callsign but the field is username — reproduce verbatim; localized via gettext).
4. Unknown username → 400 `{"success": false, "error": "Invalid username: <username>"}` (api.py:298-307, localized, interpolates the bleached value).
5. sqlalchemy IntegrityError inserting the DataPackage row (duplicate filename `<username>_CONFIG.zip` / duplicate hash from a prior POST for the same user, or invalid `uid` FK) → rollback + 400 `{"success": false, "error": "Certificate already exists for <username>"}` (api.py:334-350). NOTE: by this point the CA files on disk were ALREADY regenerated (side effects are not rolled back).
6. Any other exception (missing ca.pem → FileNotFoundError("ca.pem not found"), certificate_authority.py:124-125; any openssl subprocess failure) → 500 `{"success": false, "error": "<str(e)>"}` (api.py:376-378).

**Side effects (the full OTS CA signing flow, api.py:309-373 + certificate_authority.py):**
1. `CertificateAuthority(logger, app).issue_certificate(username, server=False)` (api.py:309-310 → certificate_authority.py:123-241):
   - requires `OTS_CA_FOLDER/ca.pem` (OTS_CA_FOLDER default `<OTS_DATA_FOLDER>/ca`, defaultconfig.py:76);
   - DELETES any existing `OTS_CA_FOLDER/certs/<username>/` recursively and recreates it (ca.py:127-130) — re-issuing nukes prior key material for that user;
   - openssl (shelled out, ca.py:134-238): new RSA-2048 key + CSR, subject `OTS_CA_SUBJECT + "/CN=<username>"` (default subject `/C=XX/ST=YY/L=ZZ…/O=ZZ/OU=OpenTAKServer`, defaultconfig.py:82-86), key passphrase = OTS_CA_PASSWORD (default "atakatak", defaultconfig.py:77); CSR signed by the CA via sign_csr() (ca.py:261-350): SHA-256, validity `-days OTS_CA_EXPIRATION_TIME` (default 3650, defaultconfig.py:78), RANDOM serial 10000-100000 (ca.py:315), extensions "client" from ca_config.cfg; ca.pem appended to `<username>.pem` for full chain (ca.py:163-171); PKCS12 export `<username>.p12` (passin/passout = OTS_CA_PASSWORD, `-legacy` flag when `openssl list -providers` succeeds, i.e. OpenSSL 3.x, ca.py:173-212); key chmod 0o620 (ca.py:214-219); decrypted `<username>.nopass.key` written (ca.py:221-238). Files left in `OTS_CA_FOLDER/certs/<username>/`: `<username>.key`, `.csr`, `.pem`, `.p12`, `.nopass.key`.
   - generate_zip() (ca.py:355-553): builds TWO data packages in the same dir and returns `["<username>_CONFIG.zip", "<username>_CONFIG_iTAK.zip"]` (ca.py:553). `<username>_CONFIG.zip` is the WinTAK-compatible NESTED package: outer zip = `MANIFEST/manifest.xml` + `80b828699e074a239066d454a76284eb/<username>.zip`; inner zip = `MANIFEST/manifest.xml` + `5c2bfcae3d98c9f4d262172df99ebac5/{preference.pref, truststore-root.p12, <username>.p12}` (folder names are the literal constants ca.py:363-364). preference.pref: connectString `<request-hostname>:<OTS_SSL_STREAMING_PORT>:ssl`, ca/client passwords = OTS_CA_PASSWORD, update-server URL `https://<host>:<OTS_MARTI_HTTPS_PORT>/api/packages` (ca.py:366-422). `<username>_CONFIG_iTAK.zip` is flat: config.pref + `<username>.p12` + truststore-root.p12 (ca.py:503-546). The truststore copied in is `OTS_CA_FOLDER/truststore-root.p12`. WARNING: generate_zip does `os.chdir()` (ca.py:462) — process-wide cwd change.
2. For EACH of the two zips, in order CONFIG then CONFIG_iTAK (api.py:312-373):
   - sha256 of the zip (api.py:313-318);
   - INSERT data_packages row: filename=`<username>_CONFIG[_iTAK].zip`, keywords="public", creator_uid=body `uid` or null, submission_time=now UTC, mime_type="application/x-zip-compressed", size, hash, submission_user=current_user.id (api.py:320-336); commit (failure → error 5 above);
   - copy the zip to `UPLOAD_FOLDER/<sha256>.zip` (api.py:352-357; UPLOAD_FOLDER default `<OTS_DATA_FOLDER>/uploads`, defaultconfig.py:195) — this is what makes it downloadable through the data-package/Marti sync endpoints (keywords "public");
   - INSERT certificates row (api.py:359-373): common_name=username, username=username (FK user.username), callsign=NULL (never set here), eud_uid=NULL (NEVER set by this endpoint), expiration_date=`datetime.today()` (naive LOCAL) + OTS_CA_EXPIRATION_TIME days, server_address=`urlparse(request.url_root).hostname`, server_port=OTS_SSL_STREAMING_PORT (8089), truststore_filename=`OTS_CA_FOLDER/certs/opentakserver/truststore-root.p12` (api.py:289-291 — note the odd `certs/opentakserver` path, stored as-is), user_cert_filename=`OTS_CA_FOLDER/certs/<username>/<username>.p12` (api.py:292-294), cert_password=OTS_CA_PASSWORD, csr=NULL, data_package_id=the row from this iteration; commit.
   - NET RESULT of one successful POST: 2 data_packages rows + 2 certificates rows (identical except data_package_id); GET /api/certificate afterwards shows BOTH.

**No other methods / no revocation API:** The route accepts only GET and POST (api.py:283). There is NO DELETE/PUT /api/certificate and NO revoke endpoint anywhere in blueprints/ (grep for revoke/crl across blueprints returns nothing). A CRL (`ca.crl`) is generated ONCE at CA creation (certificate_authority.py:92-111) and never updated; issued certs are never revoked, only superseded on disk by re-issue. Certificate rows disappear only via EUD-delete cascade or the admin purge job (`Certificate.query.delete()`, blueprints/scheduled_jobs.py:182).


### Shared shapes (eud-certificates)

=== ISO8601-4digit rendering (functions.py:143-147) === `iso8601_string_from_datetime(dt)` = `dt.strftime("%Y-%m-%dT%H:%M:%S.%f")[:-2] + "Z"` → exactly FOUR fractional digits, literal "Z", NO real tz conversion (naive values rendered as-is). Used by EUD.to_json.last_event_time, Certificate.to_json.expiration_date, DataPackage.to_json.submission_time. Contrast with the RFC-1123 HTTP-date rendering of raw datetime values in serialize() payloads (see me-status-users shared shapes).

=== Certificate.to_json (models/Certificate.py:48-59) === 9 keys: callsign, expiration_date, server_address, server_port, truststore_filename, user_cert_filename, data_package_filename, data_package_hash, eud_uid. serialize() (Certificate.py:36-46, includes cert_password + raw datetime) is NOT used by any API.

=== EUD.to_json (models/EUD.py:71-98) === 16 keys as expanded under GET /api/eud; last_point hardcoded null; data_packages a single DataPackage.to_json(False) object or null; config_hash via certificate→data_package. EUD.serialize() (EUD.py:55-69, 12 keys, HTTP-date last_event_time, user_id int) appears only nested inside User payloads (/api/me, /api/users), NOT here.

=== paginate() without model === GET /api/certificate passes no model (api.py:386) so sort_by/sort_direction are ignored (guard api.py:68); GET /api/eud passes EUD (api.py:535) so they work. Everything else (defaults 1/10, dedup of identical to_json dicts with raw `total`, 400/404 bodies) per the shared pagination contract (api.py:56-117). For /api/certificate, dedup CAN fire in principle but the two rows from one POST always differ in data_package_filename/hash, so in practice results==rows.


### Data model: EUD ↔ user ↔ certificate bindings (for equivalent C# behavior)

**Tables/relations:** euds.uid unique (EUD.py:20), euds.callsign unique (EUD.py:21), euds.user_id → user.id nullable (EUD.py:29). certificates.eud_uid → euds.uid nullable, ondelete CASCADE (Certificate.py:17-19; migration 795ebb9262d8:29) + ORM cascade "all, delete, delete-orphan" on EUD.certificate uselist=False (EUD.py:45-47) → deleting an EUD deletes its certificate row(s). certificates.username → user.username nullable (Certificate.py:24); User.certificate is a plain list relationship with no delete cascade (models/user.py:21), and User.euds likewise (user.py:19) — deleting a user (POST /api/user/delete, user_api.py:108-148) NULLs out euds.user_id / certificates.username rather than deleting them. certificates.data_package_id → data_packages.id (Certificate.py:20-22). data_packages.creator_uid → euds.uid ondelete CASCADE (DataPackage.py:20-22).

**EUD.user_id writers (all of them):**
1. SSL streaming auth (TLS 8089): eud_handler/EudHandler.py handle_auth (355-450) — on the `<auth><cot username= password= uid=>` message, after verify_password, binds/creates the EUD: existing row → `eud.user_id = user.id` (437-438), new row → created with uid+user_id (440-445); LDAP branch same at 384-403. Cert-CN auth (client cert, common_name == username) authenticates the socket (422-425) but binding happens via writer 2.
2. Device-info CoT upsert: EudHandler.parse_device_info (703-755) — on the first CoT with a `<takv>` element the EUD row is upserted with device/os/platform/version/phone/callsign AND `eud.user_id = self.user.id if self.user else None` (720), `last_event_time = <event start attr>` (718), `last_status = "Connected"` (719). WARNING: a plain-TCP (unauthenticated) connection has self.user None and OVERWRITES an existing user binding to NULL.
3. Marti certificate enrollment: POST /Marti/api/tls/signClient/v2 (blueprints/marti_api/certificate_enrollment_api.py:94-253; Basic auth where password may also be an API token, 40-65; requires CSR CN == username, 116-125). Creates `EUD(uid=clientUID, user_id=<basic-auth user>.id)` (168-175); if the EUD already exists it binds ONLY when user_id is currently NULL (176-182) — enrollment never steals an owned EUD.
4. Portal: POST /api/user/assign_eud (blueprints/ots_api/user_api.py:381-437) — body {uid, username?}; admin may (re)assign any EUD to any user; non-admin may only bind an unowned EUD (or re-bind their own) to THEMSELVES; owned-by-other + non-admin → 403 `{"success": false, "error": "<uid> is already assigned to another user"}` (418-431). (Latent bug: non-admin passing someone else's username with an unowned EUD → user stays None → AttributeError → 500, 394-396+433.)

**last_status / last_event_time producers:** "Connected" + CoT-start time on device-info upsert (EudHandler.py:718-719). "Disconnected": (a) socket close without rabbit channel → direct UPDATE to now (EudHandler.py:222-230); (b) normal path — EudHandler publishes a `t-x-d-d` disconnect CoT and cot_parser sets last_status="Disconnected", last_event_time=event start (cot_parser/cot_parser.py:1264-1285), plus the mission-unbind path (cot_parser.py:1026-1035). /api/status counts `last_status == "Connected"` rows as online_euds (api.py:261-264). A scheduled purge job deletes EUDs whose last_event_time is older than a cutoff (scheduled_jobs.py:400).

**Certificate.eud_uid binding:** set in EXACTLY ONE place — the Marti enrollment flow at creation time: `certificate.eud_uid = uid` (clientUID query param) with callsign copied from the (usually brand-new, so NULL) EUD row, server_port=OTS_MARTI_HTTPS_PORT, user_cert_filename=`.pem` path, csr path recorded (certificate_enrollment_api.py:184-207); on IntegrityError the existing cert row for that eud_uid is updated in place with fresh expiry/paths (208-232). It is NOT a callsign→EUD lookup, and it is NEVER backfilled later: certs created by POST /api/certificate keep eud_uid=NULL forever (nothing anywhere updates Certificate.eud_uid when an EUD connects). Consequently the two creation paths produce disjoint shapes — portal rows: username set, eud_uid/callsign NULL, data_package linked, port 8089, .p12 path; enrollment rows: eud_uid set, username NULL, no data_package, port 8443, .pem path. A C# implementation that wants `config_hash`/`data_packages` to ever be non-null on GET /api/eud must replicate the portal-row linkage (cert→data_package) AND an eud_uid binding, which stock OTS never combines.

**Revocation:** not modeled. No API, no CRL refresh, no cert status column; "revoking" in OTS practice = deactivate the user (POST /api/user/deactivate) which blocks streaming auth (EudHandler.py:418-421) and Marti basic auth, while already-issued TLS certs remain cryptographically valid until expiry (default 3650 days).

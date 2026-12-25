namespace GpuLab
{
    /// <summary>The game scene's shaders. The capitals in quality settings (SSRRAYS...) are filled in by GameScene from its level.</summary>
    internal static class GameShaders
    {
        private const string Head = "#version 430\n";
        /// <summary>One triangle over the whole picture.</summary>
        public const string Full = Head + @"out vec2 uv; void main() { uv = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2); gl_Position = vec4(uv * 2 - 1, 0., 1.); }";

        public const string Mesh = Head + @"invariant gl_Position; layout(location=0) in vec3 p; layout(location=1) in vec3 n; layout(location=2) in float m;
uniform mat4 M[27], PM[27], VP, NVP, PVP; out vec3 op, on, wn; out vec4 now, was; flat out int mat, inst;
void main() { inst = gl_InstanceID; mat4 w = M[gl_InstanceID]; vec4 q = w * vec4(p, 1.); op = p; on = n; wn = mat3(w) * n; now = NVP * q; was = PVP * (PM[gl_InstanceID] * vec4(p, 1.)); mat = int(m + .5); gl_Position = VP * q; }";
        public const string Shadow = Head + @"invariant gl_Position; layout(location=0) in vec3 p; uniform mat4 M[27], VP; void main() { mat4 w = M[gl_InstanceID]; vec4 q = w * vec4(p, 1); gl_Position = VP * q; }";
        public const string Nothing = Head + "void main() {}";

        /// <summary>Surface textures, drawn once at the start: smudges, scratches, grain. All repeat seamlessly.</summary>
        public const string Bake = Head + @"in vec2 uv; out vec4 o; uniform int kind;
float h(vec2 p) { vec3 q = fract(vec3(p.xyx) * .1031); q += dot(q, q.yzx + 33.33); return fract((q.x + q.y) * q.z); }
float vn(vec2 p, vec2 per) { vec2 i = floor(p), f = fract(p); f = f * f * (3 - 2 * f); vec2 a = mod(i, per), b = mod(i + 1, per);
  return mix(mix(h(a), h(vec2(b.x, a.y)), f.x), mix(h(vec2(a.x, b.y)), h(b), f.x), f.y); }
float fbm(vec2 u, vec2 per, int n) { float s = 0, a = .5; for (int i = 0; i < n; i++) { s += a * vn(u * per + i * 7, per); per *= 2; a *= .5; } return s; }
void main() {
  if (kind == 0) o = vec4(fbm(uv, vec2(8), 8), fbm(uv + .37, vec2(16), 7), abs(fbm(uv, vec2(5), 8) * 2 - 1), fbm(uv + .7, vec2(64), 5));
  else if (kind == 1) { float s = 0; for (int i = 0; i < 4; i++) { vec2 per = i % 2 == 0 ? vec2(3 + i, 900 + 200 * i) : vec2(900 + 200 * i, 3 + i); s = max(s, smoothstep(.86, .99, vn(uv * per, per)) * vn(uv * 24 + i, vec2(24))); } o = vec4(s, vn(uv * vec2(2, 1800), vec2(2, 1800)), fbm(uv, vec2(12), 6), 1.); }
  else if (kind == 2) o = vec4(vn(uv * 1500, vec2(1500)), vn(uv * 700, vec2(700)), fbm(uv, vec2(200), 4), h(floor(uv * 2048)));
}";

        public const string Material = Head + @"in vec3 op, on, wn; in vec4 now, was; flat in int mat, inst; uniform vec3 LED[9]; uniform sampler2D tx[5]; uniform vec3 eye; uniform mat4 IVP;
layout(location=0) out vec4 oAlb; layout(location=1) out vec4 oNrm; layout(location=2) out vec4 oEmi; layout(location=3) out vec2 oVel;
const vec4 T[13] = vec4[](vec4(.030,.032,.037,.55), vec4(.006,.035,.018,.05), vec4(.16,.165,.18,.95), vec4(.32,.33,.35,1), vec4(.02,.03,.04,.9), vec4(1,.7,.4,0), vec4(.80,.36,.20,1), vec4(1.,.71,.29,1), vec4(.66,.68,.71,1), vec4(.012,.012,.014,0), vec4(.02,.3,.9,0), vec4(.010,.011,.014,0), vec4(.020,.021,.024,0));
const float R[13] = float[](.36, .42, .30, .28, .06, .5, .20, .24, .30, .42, .4, .10, .34);
vec4 tri(sampler2D t, vec3 p, vec3 w, float s) { return texture(t, p.yz * s) * w.x + texture(t, p.xz * s + .31) * w.y + texture(t, p.xy * s + .67) * w.z; }
void main() {
  vec3 w = pow(abs(normalize(on)), vec3(6)); w /= w.x + w.y + w.z; float s = mat == 11 ? .025 : .09;
  vec4 smudge = vec4(0), scr = vec4(0), grain = vec4(0); float k = 1, z = 0;
  for (int i = 0; i < TEXLAYERS; i++) { float f = s * exp2(float(i) * 1.37); smudge += k * tri(tx[0], op + float(i) * 1.7, w, f); scr += k * tri(tx[1], op.yzx + float(i), w.yzx, f * 1.3); grain += k * tri(tx[2], op, w, f * 1.1); z += k; k *= .62; }
  smudge /= z; scr /= z; grain /= z; vec3 a = T[mat].rgb; float metal = T[mat].a, r = R[mat];
  if (mat == 1) { vec4 t = abs(on.z) > .5 ? texture(tx[3], vec2(op.x / 30.4 + .5, (op.y + 7) / 13.4)) : vec4(0); a = mix(a, vec3(.012,.075,.042), t.r); a = mix(a, vec3(.9,.62,.28), t.g); a = mix(a, vec3(.55), t.b); metal = mix(metal, 1., t.g); r = mix(r - .08 * t.r, .2, t.g); }
  if (mat == 12 && on.z > .5) a = mix(a, vec3(.62), texture(tx[3], vec2(op.x / 30.4 + .5, (op.y + 7) / 13.4)).b);
  a *= .72 + .56 * smudge.x; r = clamp(r + .34 * (smudge.y - .5) + .10 * (grain.y - .5) + .25 * scr.x, .05, 1.); a += metal * .10 * scr.x; if (mat == 8 || mat == 3) r += .10 * (scr.y - .5);
  float groove = 0, line = 0; vec3 lamp = vec3(0);
  if (mat == 11) { vec2 c = op.xy / 14 + .5, f = abs(fract(c) - .5) * 14; float e = 7 - max(f.x, f.y), px = length(fwidth(op.xy)); groove = 1 - smoothstep(.09, .14 + px, e); vec2 id = floor(c); r += .10 * (fract(sin(dot(id, vec2(12.99, 78.23))) * 43758.5) - .5); a *= 1 - .85 * groove;
    vec2 m = abs(mod(op.xy + 21, 42) - 21); line = (1 - smoothstep(.05, .07 + px, m.y)) * smoothstep(160., 60., length(op.xy)); lamp = LED[0] * 2.2 * line; }
  if (mat == 5) { bool hub = op.z < 2; vec4 t = vec4(0); if (hub && on.z > .5) t = texture(tx[4], (op.xy / 1.9 + .5) * .5); else if (!hub && abs(on.y) > .5) t = texture(tx[4], vec2((on.y < 0 ? op.x : -op.x) / 7 + .5, (on.y < 0 ? .75 : .875) + .125 * clamp((op.z - 3.5) / .8, 0., 1.))); a = mix(vec3(.018,.019,.022), vec3(.42,.44,.48), t.r); metal = t.r; r = .30; lamp = LED[hub ? inst / 3 : inst] * 4 * t.b; }
  if (mat == 7) { a = T[7].rgb * (.92 + .1 * smudge.x); r = .11 + .06 * smudge.y; }
  vec3 n = normalize(wn), v = normalize(eye - vec3(0)); float hgt = (mat == 11 ? .02 : .006) * (smudge.w + .7 * grain.x + 1.2 * scr.x) - .05 * groove;
  vec4 q = IVP * vec4(now.xy / now.w, now.z / now.w, 1.); vec3 P = q.xyz / q.w; if (dot(n, eye - P) < 0) n = -n;
  vec3 dx = dFdx(P), dy = dFdy(P), r1 = cross(dy, n), r2 = cross(n, dx); float det = dot(dx, r1); vec3 g = sign(det) * (dFdx(hgt) * r1 + dFdy(hgt) * r2); n = normalize(abs(det) * n - .5 * g);
  oAlb = vec4(sqrt(clamp(a, 0., 1.)), metal); oNrm = vec4(n, clamp(r, .05, 1.)); vec3 glint = vec3(0); if (mat == 7) { vec3 e = reflect(normalize(P - eye), n); glint = vec3(1.,.56,.13) * (.05 + .55 * smoothstep(.45, .85, e.z)) + vec3(1.,.80,.45) * 1.6 * smoothstep(.90, .99, e.z); }
  oEmi = vec4(mat == 10 ? LED[inst] * 9 : lamp + glint, 1); oVel = (now.xy / now.w - was.xy / was.w) * .5;
}";

        /// <summary>Shared by the screen passes: read back position and depth, noise, the studio around the scene.</summary>
        private const string Common = @"in vec2 uv; uniform sampler2D dep, nrm, alb; uniform mat4 IVP, NVP; uniform vec3 eye, LP[4], LC[4]; uniform float frame;
const float PI = 3.14159265, N_ = .5, F_ = 700.;
vec3 pos(vec2 u, float d) { vec4 q = IVP * vec4(vec3(u, d) * 2 - 1, 1.); return q.xyz / q.w; }
float lin(float d) { return N_ * F_ / (F_ - d * (F_ - N_)); }
float ign(vec2 p) { return fract(52.9829189 * fract(dot(p + 5.588238 * mod(frame, 64.), vec2(.06711056, .00583715)))); }
vec2 rnd(int i) { float a = ign(gl_FragCoord.xy + float(i) * 17.13), b = ign(gl_FragCoord.yx + float(i) * 31.7 + 91.); return vec2(a, b); }
vec3 env(vec3 d, float r) { vec3 c = mix(vec3(.010,.013,.020), vec3(.045,.065,.105), smoothstep(-.3, 1., d.z)); for (int i = 0; i < 4; i++) { float a = dot(d, normalize(LP[i])); c += LC[i] * .0011 * smoothstep(cos(.24 + r * .9), cos(.17), a) / (1 + 10 * r * r); } return c; }
vec3 panels(vec3 d, float r) { float az = atan(d.y, d.x); return vec3(1.,.96,.9) * 1.5 * smoothstep(.35 - r * .5, .6 + r * .3, sin(az * 3 + .6)) * smoothstep(.12 - r * .2, .3, d.z) * smoothstep(.95 + r * .2, .7, d.z) / (1 + 5 * r * r); }
vec3 air(vec3 d) { return mix(vec3(.013,.019,.032), vec3(.002,.003,.005), smoothstep(-.02, .30, d.z)); }
void basis(vec3 n, out vec3 t, out vec3 b) { t = normalize(abs(n.z) < .9 ? cross(n, vec3(0,0,1)) : cross(n, vec3(1,0,0))); b = cross(n, t); }
";
        /// <summary>Darkening where surfaces are close to each other.</summary>
        public const string Occlusion = Head + Common + @"out float o; void main() { float d = texture(dep, uv).r; if (d == 1) { o = 1; return; } vec3 p = pos(uv, d), n = texture(nrm, uv).xyz, t, b; basis(n, t, b); float s = 0, z0 = lin(d), ph = ign(gl_FragCoord.xy);
  for (int i = 0; i < AOSAMPLES; i++) { float f = (float(i) + ph) / float(AOSAMPLES), a = float(i) * 2.39996 + ph * 6.283, c = 1 - f * .92; vec3 v = (t * cos(a) + b * sin(a)) * sqrt(1 - c * c) + n * c; float rr = mix(.08, 2.6, f * f);
    vec4 q = NVP * vec4(p + n * .02 + v * rr, 1.); vec2 u = q.xy / q.w * .5 + .5; float z = lin(texture(dep, u).r); if (z < q.w - .02) s += smoothstep(0., 1., 2.6 / max(.001, abs(z0 - z))); }
  o = pow(1. - s / float(AOSAMPLES), 1.4); }";

        /// <summary>
        /// Four studio lamps of real size (LAMP), the light rings, and light in the dusty air. The shadow of a lamp gets softer the further it falls
        /// from what throws it: 'lit' first looks how far that is (shd = the same depth pictures, read as numbers), then blurs that wide, following
        /// the surface's slope. 'touch' adds the thin shadows in small gaps, which the depth pictures are too coarse for.
        /// </summary>
        public const string Light = Head + Common + @"uniform sampler2D ao, emi; uniform sampler2DArrayShadow shw; uniform mat4 LVP[4]; uniform vec3 rings[27], LED[9]; out vec4 o;
const float LAMP = 1.5; uniform sampler2DArray shd;
float far(float z) { return 640. / (160. - z * 156.); }
vec3 on(int i, vec3 p) { vec4 q = LVP[i] * vec4(p, 1.); return q.xyz / q.w * .5 + .5; }
float lit(int i, vec3 p, vec3 n) { vec3 s = on(i, p), t, b; if (any(lessThan(s.xy, vec2(0))) || any(greaterThan(s.xy, vec2(1)))) return 1.; basis(n, t, b); vec3 e = on(i, p + t * .05) - s, f = on(i, p + b * .05) - s; float det = e.x * f.y - e.y * f.x;
  vec2 g = abs(det) < 1e-12 ? vec2(0) : clamp(vec2(e.z * f.y - f.z * e.y, f.z * e.x - e.z * f.x) / det, vec2(-.6), vec2(.6)); float a = ign(gl_FragCoord.xy + float(i) * 9.) * 6.283, zr = far(s.z), w = LAMP / (2.4 * zr) * .45, m = 0, k = 0;
  for (int c = 0; c < SHADOWTAPS; c++) { float q = sqrt((float(c) + .5) / float(SHADOWTAPS)), h = a + float(c) * 2.39996; vec2 u = vec2(cos(h), sin(h)) * q * w; float z = texture(shd, vec3(s.xy + u, i)).r; if (z < s.z + dot(g, u) - .00006) { m += far(z); k += 1; } }
  if (k < .5) return 1.; m /= k; w = clamp(LAMP * (zr - m) / m / (2.4 * zr), .0007, .014); float r = 0;
  for (int c = 0; c < SHADOWTAPS; c++) { float q = sqrt((float(c) + .5) / float(SHADOWTAPS)), h = a + 1. + float(c) * 2.39996; vec2 u = vec2(cos(h), sin(h)) * q * w; r += texture(shw, vec4(s.xy + u, i, s.z + dot(g, u) - .00006)); } return r / float(SHADOWTAPS); }
float touch(vec3 p, vec3 L, float dist) { float j = ign(gl_FragCoord.xy + 41.); for (int k = 0; k < 10; k++) { vec4 q = NVP * vec4(p + L * .5 * (float(k) + j + .3) / 10., 1.); vec2 u = q.xy / q.w * .5 + .5; float z = lin(textureLod(dep, u, 0.).r), e = q.w - z; if (e > .0015 * dist && e < .3) return .25 + .75 * smoothstep(.3, 1., (float(k) + j) / 10.); } return 1.; }
void main() { float d = texture(dep, uv).r; vec3 p = pos(uv, min(d, .99999)), v = normalize(eye - p), c = vec3(0); float dist = length(p - eye);
  if (d < 1) { vec4 A = texture(alb, uv), Nn = texture(nrm, uv); vec3 n = Nn.xyz, a = A.rgb * A.rgb, f0 = mix(vec3(.04), a, A.a); float r = Nn.w, al = r * r, nv = max(dot(n, v), .001), oc = texture(ao, uv).r; vec3 df = a * (1 - A.a);
    for (int i = 0; i < 4; i++) { vec3 L = LP[i] - p; float l2 = dot(L, L); L /= sqrt(l2); float nl = dot(n, L); if (nl <= 0) continue; vec3 h = normalize(L + v); float nh = max(dot(n, h), 0.), aw = clamp(al + LAMP / (3. * sqrt(l2)), 0., 1.), a2 = max(aw * aw, .0004), q = nh * nh * (a2 - 1) + 1, D = max(al * al, .0004) / (PI * q * q), k = al * .5, G = 1 / ((nl * (1 - k) + k) * (nv * (1 - k) + k) * 4); vec3 F = f0 + (1 - f0) * pow(1. - max(dot(v, h), 0.), 5.);
      float s = lit(i, p + n * .05, n); if (s > 0) s *= touch(p + n * .012, L, dist); c += LC[i] / l2 * nl * s * (df / PI * (1 - F) + min(D * G, 40.) * F); }
    for (int i = 0; i < 27; i++) { vec3 L = rings[i] - p; float l2 = dot(L, L) + 5; if (l2 > 900) continue; L /= sqrt(l2); vec3 h = normalize(L + v); float a2 = max(al * al, .02), q = pow(max(dot(n, h), 0.), 2.) * (a2 - 1) + 1; c += LED[i / 3] * 4 / l2 * max(dot(n, L) + .15, 0.) * (df + f0 * a2 / (4 * q * q)); }
    c += df * (vec3(.05,.062,.085) * (.6 + .4 * n.z)) * oc; c *= mix(1., oc, .45); c += texture(emi, uv).rgb; }
  else c = air(-v);
  c = mix(air(-v), c, exp(-max(dist - 38, 0.) * .02)); vec3 fog = vec3(0); float len = min(dist, 95.), st = len / float(FOGSTEPS), j = ign(gl_FragCoord.xy + 3.);
  for (int i = 0; i < FOGSTEPS; i++) { vec3 q = eye - v * (float(i) + j) * st; for (int k = 0; k < 4; k++) { vec4 e = LVP[k] * vec4(q, 1.); vec3 s = e.xyz / e.w * .5 + .5; vec3 L = LP[k] - q; float cone = smoothstep(.95, .2, length(s.xy * 2 - 1)); fog += LC[k] / dot(L, L) * cone * texture(shw, vec4(s.xy, k, s.z)); } }
  o = vec4(c + fog * st * .000085, 1.); }";

        /// <summary>Bounced light: what each surface receives from the lit surfaces and light strips around it, so they brighten and tint each other.</summary>
        public const string Bounce = Head + Common + @"uniform sampler2D col; out vec4 o;
void main() { float d = texture(dep, uv).r; o = vec4(0, 0, 0, 1); if (d == 1) return; vec3 p = pos(uv, d), n = texture(nrm, uv).xyz, t, b, sum = vec3(0); basis(n, t, b); vec4 c0 = NVP * vec4(p + n * .03, 1.);
  for (int k = 0; k < GIRAYS; k++) { vec2 x = rnd(k + 11); float st = sqrt(x.x); vec3 l = (t * cos(x.y * 6.283) + b * sin(x.y * 6.283)) * st + n * sqrt(1 - x.x); vec4 c1 = NVP * vec4(l, 0.); float pt = 0, j = ign(gl_FragCoord.xy + float(k) * 5.3 + 29.);
    for (int i = 0; i < GISTEPS; i++) { float f = (float(i) + j + .1) / float(GISTEPS), T = 14 * f * f; vec4 q = c0 + c1 * T; if (q.w < N_) break; vec2 u = q.xy / q.w * .5 + .5; if (any(lessThan(u, vec2(0))) || any(greaterThan(u, vec2(1)))) break; float z = lin(textureLod(dep, u, 0.).r);
      if (q.w > z + .01 && q.w - z < .3 + (T - pt)) { if (dot(texture(nrm, u).xyz, l) < .1) sum += min(textureLod(col, u, 0.).rgb, vec3(9)); break; } pt = T; } }
  o = vec4(sum / float(GIRAYS), 1.); }";

        /// <summary>Reflections: rays walked through the picture, the studio where they leave it.</summary>
        public const string Reflect = Head + Common + @"uniform sampler2D col, ao, gi; out vec4 o;
vec3 bounced(vec3 n, float z) { float a = ign(gl_FragCoord.xy + 13.) * 6.283, w = 1.; vec3 s = texture(gi, uv).rgb; vec2 px = 1. / textureSize(gi, 0); for (int i = 0; i < 20; i++) { float h = a + float(i) * 2.39996; vec2 u = uv + vec2(cos(h), sin(h)) * sqrt((float(i) + .5) / 20.) * 14. * px; float k = exp(-abs(lin(texture(dep, u).r) - z) * 5.) * pow(max(dot(texture(nrm, u).xyz, n), 0.), 6.); s += texture(gi, u).rgb * k; w += k; } return s / w; }
void main() { float d = texture(dep, uv).r; vec3 base = texture(col, uv).rgb; if (d == 1) { o = vec4(base, 1.); return; } vec4 A = texture(alb, uv), Nn = texture(nrm, uv); vec3 p = pos(uv, d), v = normalize(eye - p), n = Nn.xyz, a = A.rgb * A.rgb, f0 = mix(vec3(.04), a, A.a), t, b, sum = vec3(0); float r = Nn.w, al = r * r, nv = max(dot(n, v), 0.); basis(n, t, b);
  for (int k = 0; k < SSRRAYS; k++) { vec2 x = rnd(k); float th = sqrt(x.x * .85 / (1 + (al * al - 1) * x.x * .85)), ct = sqrt(max(0., 1 - x.x * .85) / (1 + (al * al - 1) * x.x * .85)), st = sqrt(max(0., 1 - ct * ct)); vec3 h = normalize(t * st * cos(x.y * 6.283) + b * st * sin(x.y * 6.283) + n * ct), l = reflect(-v, h); if (dot(l, n) <= 0) l = reflect(-v, n);
    vec3 hit = (env(l, r) + A.a * panels(l, r)) * mix(1., texture(ao, uv).r, .8); vec4 c0 = NVP * vec4(p + n * .03, 1.), c1 = NVP * vec4(l, 0.); float pt = 0, j = ign(gl_FragCoord.xy + float(k) * 7.);
    for (int i = 0; i < SSRSTEPS; i++) { float f = (float(i) + j + .15) / float(SSRSTEPS), T = 60 * f * f; vec4 q = c0 + c1 * T; if (q.w < N_) break; vec2 u = q.xy / q.w * .5 + .5; if (any(lessThan(u, vec2(0))) || any(greaterThan(u, vec2(1)))) break; float z = lin(textureLod(dep, u, 0.).r);
      if (q.w > z + .01 && q.w - z < .35 + (T - pt) * 1.2) { float lo = pt, hi = T; for (int e = 0; e < 5; e++) { float m = (lo + hi) * .5; q = c0 + c1 * m; u = q.xy / q.w * .5 + .5; if (q.w > lin(textureLod(dep, u, 0.).r)) hi = m; else lo = m; } vec2 ed = smoothstep(vec2(0), vec2(.08), u) * smoothstep(vec2(0), vec2(.08), 1 - u); hit = mix(hit, min(textureLod(col, u, 0.).rgb, vec3(12)), ed.x * ed.y); break; } pt = T; }
    sum += hit / (1 + max(hit.r, max(hit.g, hit.b))); }
  vec3 F = f0 + (max(vec3(1. - r), f0) - f0) * pow(1. - nv, 5); sum /= float(SSRRAYS); sum /= max(.05, 1 - max(sum.r, max(sum.g, sum.b))); o = vec4(base + max(a, .05) * (1 - .8 * A.a) * 2.6 * bounced(n, lin(d)) + sum * F, 1.); }";

        /// <summary>Blends with the frames before: smooth edges, quiet noise.</summary>
        /// <summary>Drifting smoke (the first "smoke" ones: big, soft, many layers over each other) and dust (small bright specks), all placed by the
        /// time alone, so the fixed picture of the check comes out the same. Lit by the fans' rings and the lamps, added onto the picture.</summary>
        public const string Air = Head + @"uniform mat4 VP; uniform vec3 eye, side, up, rings[27], LED[9], LP[4], LC[4]; uniform float t, smoke; out vec2 q; flat out vec3 c; out float z; flat out float kind, seed;
vec3 h(float n) { return fract(sin(vec3(n, n + 31.7, n + 71.3) * 12.9898) * 43758.5453); }
void main() { float i = float(gl_VertexID / 6); int k = gl_VertexID % 6; q = vec2(k == 1 || k == 2 || k == 4 ? 1 : -1, k == 2 || k == 4 || k == 5 ? 1 : -1); vec3 a = h(i), b = h(i + 911.); kind = i < smoke ? 1 : 0; seed = b.x;
  vec3 p = vec3(a.x * 60 - 30, a.y * 50 - 25, kind > .5 ? 2 + a.z * 11 : a.z * 20); p += vec3(sin(t * (.10 + .15 * b.x) + b.y * 6.28), cos(t * (.12 + .1 * b.y) + b.z * 6.28), 0) * (1.5 + 2 * b.z); p.z = mod(p.z + t * (.15 + .35 * b.z), kind > .5 ? 13. : 20.);
  float fade = kind > .5 ? smoothstep(0., 3., p.z) * smoothstep(13., 9., p.z) : 1.; c = vec3(0);
  for (int r = 0; r < 27; r++) { vec3 d = rings[r] - p; c += LED[r / 3] * (kind > .5 ? 9. : 16.) / (3. + dot(d, d)); } for (int l = 0; l < 4; l++) { vec3 d = LP[l] - p; c += LC[l] * vec3(1, .95, .9) * .35 / (20. + dot(d, d)); }
  float s = kind > .5 ? 4. + 5. * b.y : .018 + .035 * b.y * b.y; c *= fade * (kind > .5 ? .0075 : .32); vec3 w = p + (side * q.x + up * q.y) * s; gl_Position = VP * vec4(w, 1); z = gl_Position.w; }";
        public const string AirPix = Head + @"in vec2 q; flat in vec3 c; in float z; flat in float kind, seed; uniform sampler2D dep, tx; uniform float t; out vec4 o;
void main() { float r = dot(q, q); if (r >= 1.) discard; float d = 350. / (700. - texelFetch(dep, ivec2(gl_FragCoord.xy), 0).r * 699.5), a = (1. - r) * (1. - r) * clamp((d - z) / (kind > .5 ? 2.5 : .1), 0., 1.) * clamp((z - 1.5) * .3, 0., 1.);
  if (a <= 0.) discard; if (kind > .5) { vec2 u = q * .11 + vec2(seed * 7.3, seed * 3.1); vec2 w = texture(tx, u + t * .004).xy - .5; float n = texture(tx, u * 1.7 + w * .10 - t * .006).x * texture(tx, u * 3.9 - w * .07).y; a *= smoothstep(.10, .55, n) * 1.6; }
  o = vec4(c * a, 1); }";

        public const string Smooth = Head + @"in vec2 uv; out vec4 o; uniform sampler2D col, hist, vel; uniform float fresh;
vec3 y(vec3 c) { return c / (1 + max(c.r, max(c.g, c.b))); } vec3 iy(vec3 c) { return c / max(.001, 1 - max(c.r, max(c.g, c.b))); }
void main() { ivec2 q = ivec2(gl_FragCoord.xy); vec3 c = y(texelFetch(col, q, 0).rgb), m = vec3(0), s = vec3(0); for (int i = -1; i <= 1; i++) for (int j = -1; j <= 1; j++) { vec3 e = y(texelFetch(col, clamp(q + ivec2(i, j), ivec2(0), textureSize(col, 0) - 1), 0).rgb); m += e; s += e * e; } m /= 9; s = sqrt(max(vec3(0), s / 9 - m * m));
  vec2 v = texelFetch(vel, q, 0).xy, u = uv - v; vec3 h = clamp(y(texture(hist, u).rgb), m - 1.6 * s, m + 1.6 * s); float k = any(lessThan(u, vec2(0))) || any(greaterThan(u, vec2(1))) ? 1. : mix(.07, .25, clamp(length(v) * 60, 0., 1.)); o = vec4(iy(mix(h, c, max(k, fresh))), 1.); }";
        /// <summary>The camera's lens: out of focus in front and behind, streaks where things move while the shutter is open.</summary>
        public const string Lens = Head + @"in vec2 uv; out vec4 o; uniform sampler2D col, dep, vel; uniform float focus;
float lin(float d) { return 350. / (700. - d * 699.5); } float coc(float z) { return clamp(abs(z - focus) / z - .10, 0., .7); }
void main() { vec2 px = 1. / textureSize(col, 0), v = texture(vel, uv).xy * .5; v *= min(1., .03 / max(length(v), .00001)); float jit = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(.06711056, .00583715)))), z = lin(texture(dep, uv).r), c = coc(z) * 16.; vec4 s = vec4(texture(col, uv).rgb, 1);
  for (int i = 0; i < 28; i++) { float f = (float(i) + .5) / 28, a = float(i) * 2.39996, k = sqrt(f) * max(c, 1.) ; vec2 off = c > .3 ? vec2(cos(a), sin(a)) * k : vec2(0), u = uv + off * px + v * (fract(float(i) * .61803) - .5 + (jit - .5) / 24.); float zs = lin(texture(dep, u).r), w = zs > z - .6 ? 1. : clamp(coc(zs) * 16. - k + 1., 0., 1.); if (zs > z + 2. && c < .3) w *= .25; s += vec4(min(texture(col, u).rgb, vec3(30)), 1) * w; }
  o = vec4(s.rgb / s.a, 1); }";
        public const string Down = Head + @"in vec2 uv; out vec4 o; uniform sampler2D col; uniform float first; void main() { vec2 t = 1. / textureSize(col, 0); vec3 c = texture(col, uv).rgb * .2; for (int i = 0; i < 8; i++) { float a = float(i) * .7854; c += texture(col, uv + vec2(cos(a), sin(a)) * t * (i % 2 == 0 ? 1.2 : 2.2)).rgb * .1; } if (first > 0) c = min(max(c - 1.1, 0.), vec3(20)); o = vec4(c, 1.); }";
        public const string Up = Head + @"in vec2 uv; out vec4 o; uniform sampler2D col; void main() { vec2 t = 1. / textureSize(col, 0); vec3 c = vec3(0); for (int i = -1; i <= 1; i++) for (int j = -1; j <= 1; j++) c += texture(col, uv + vec2(i, j) * t).rgb * float((2 - abs(i)) * (2 - abs(j))) / 16; o = vec4(c * .75, 1.); }";
        public const string Final = Head + @"in vec2 uv; out vec4 o; uniform sampler2D col, glow; void main() { vec2 q = uv - .5; vec3 c = texture(col, uv).rgb + texture(glow, uv).rgb * .22; c *= 1.15 * (1 - .95 * dot(q, q)); c = clamp(c * (2.51 * c + .03) / (c * (2.43 * c + .59) + .14), 0., 1.); o = vec4(pow(c, vec3(1 / 2.2)) + (fract(sin(dot(gl_FragCoord.xy, vec2(12.9898, 78.233))) * 43758.5) - .5) / 255, 1.); }";
        public const string Show = Head + @"in vec2 uv; out vec4 o; uniform sampler2D col; void main() { o = texture(col, uv); }";
    }
}

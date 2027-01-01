// Port of tvos-suite/design/materials/{Glass,GlassLighting,GlassSample,MenuBlur,Dither}.
// Source texels are physical pixels. Lens geometry and reflection widths are in DIPs.
cbuffer Lens : register(b0)
{
    float2 size;
    float2 extent;
    float2 inset;
    float scale;
    float light;
};
Texture2D<float4> image : register(t0);
Texture2D<float4> field : register(t1);
Texture2D<float4> desktop : register(t2);
SamplerState bilinear : register(s0);

struct Pixel { float4 position : SV_Position; float2 uv : TEXCOORD0; };
Pixel Vertex(uint index : SV_VertexID)
{
    Pixel p;
    p.uv = float2((index << 1) & 2, index & 2);
    p.position = float4(p.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return p;
}

// Skip shading and presentation when the local background is unchanged.
// An occlusion query counts only changed RGB pixels, ignoring desktop alpha.
void Compare(Pixel p)
{
    int3 at = int3(p.position.xy, 0);
    if (all(image.Load(at).rgb == field.Load(at).rgb)) discard;
}

// MenuBlur.buildKernel(14, 5.8), pairs combined by the linear sampler.
static const float3 luma = float3(.213,.715,.072);

float3 blurMenu(float2 uv, float2 axis)
{
    const float offsets[] = {1.488854, 3.474013, 5.459217, 7.444493, 9.429865, 11.415359, 13.400998};
    const float weights[] = {.13423391, .11582209, .08881022, .06051673, .03664601, .01972032, .00943047};
    float3 c = image.SampleLevel(bilinear, uv, 0).rgb * .06964050;
    [unroll] for (int i = 0; i < 7; ++i)
    {
        float2 offset = axis * offsets[i];
        c += (image.SampleLevel(bilinear, uv + offset, 0).rgb +
              image.SampleLevel(bilinear, uv - offset, 0).rgb) * weights[i];
    }
    return c;
}

// Average a source footprint before the wide blur. On text and
// thin stripes, sparse high-DPI samples otherwise alias into a grid.
float4 Prefilter(Pixel p) : SV_Target
{
    float2 o = min(1.0, .5 * scale) / extent;
    float3 c = image.SampleLevel(bilinear, p.uv + o, 0).rgb
             + image.SampleLevel(bilinear, p.uv - o, 0).rgb
             + image.SampleLevel(bilinear, p.uv + float2(o.x, -o.y), 0).rgb
             + image.SampleLevel(bilinear, p.uv + float2(-o.x, o.y), 0).rgb;
    return float4(c * .25, 1);
}

float4 Horizontal(Pixel p) : SV_Target
{
    return float4(blurMenu(p.uv, float2(2 * scale / extent.x, 0)), 1);
}

// The grid behind the Mac status capsule stays registered with the desktop.
// Only a narrow shoulder at the edge bends the ray toward the centre.
float4 Geometry(Pixel p) : SV_Target
{
    p.position.xy -= ceil(.5 * scale);
    float2 centered = p.position.xy - size * .5;
    float r = size.y * .5;
    float2 delta = float2(centered.x - clamp(centered.x, r - size.x*.5, size.x*.5 - r), centered.y);
    float len = length(delta);
    float2 n = delta / max(.0001, len);
    float depth = (r - len) / scale;
    // The Mac contour eases into the straight edges rather than joining
    // the semicircle abruptly. Peak inset at the shoulder is 0.75 px at 2x.
    float along = (size.x * .5 - abs(centered.x) - r) / scale + 2;
    float q = along / (along < 0 ? 6.3 : 8.6);
    depth -= .375 * exp2(-q*q) * abs(n.y);
    float t = saturate(depth / 13);
    // Displacement measured by correlating each scanline of the
    // refracted text chart against the same chart without the banner.
    float bend = 21.9 * scale * (1 - t) * (1 - t) / (1 + 1.85 * t);
    bend *= 1 + .88 * t * t;
    return float4((p.position.xy + inset - n * bend) / extent, depth, n.y);
}

float areaInside(float distancePx, float major, float minor)
{
    float t = abs(distancePx);
    float tail = max(0, .5 * (major + minor) - t);
    float outside = t < .5 * (major - minor) ? .5 - t / major : tail * tail / max(1e-5, 2 * major * minor);
    return distancePx >= 0 ? 1 - outside : outside;
}

float4 Material(Pixel p) : SV_Target
{
    float4 lens = field.Load(int3(p.position.xy, 0));
    p.position.xy -= ceil(.5 * scale);
    float d = lens.z;
    // At 2x the darkest pixel lies one column outside the glass. Integrate
    // the two disjoint areas so the curved contour never tints the interior.
    float2 normal = float2(sqrt(saturate(1 - lens.w * lens.w)), abs(lens.w));
    float major = max(normal.x, normal.y), minor = min(normal.x, normal.y);
    float outer = areaInside((d + .5) * scale, major, minor);
    if (outer <= 0) return 0;
    float coverage = areaInside(d * scale, major, minor);
    float attenuation = max(.16 * light, .48 * (1 - normal.y));
    float outline = (outer - coverage) * attenuation;
    // A continuous optical footprint across the whole refracted surface.
    // On the 2x text charts the edge spread is about one physical pixel.
    float2 offset = .67 * scale / extent;
    float3 ray = 0;
    [unroll] for (int j = -1; j <= 1; ++j)
    [unroll] for (int i = -1; i <= 1; ++i)
        ray += desktop.SampleLevel(bilinear, lens.xy + offset * float2(i,j), 0).rgb *
            ((2 - abs(i)) * (2 - abs(j)) / 16.0);
    float3 surround = blurMenu((p.position.xy + inset) / extent, float2(0, 2 * scale / extent.y));
    float avg = dot(surround, luma);
    float l = dot(ray, luma);
    // Fitted to the neutral steps and moving black/white edge on the MacBook.
    float tone = .125 + l * (.98 - .385*l) + (.36*l - .05) * (avg-l);
    float3 col = tone + 1.03 * (ray-l) + .11 * (surround-avg);
    if (light > .5)
        // Light-mode neutral ramp: 107..253, retaining local colour and refraction.
        col = .42 + .574*l + (.47 - .54*l) * (avg-l) + .86 * (ray-l) + .05 * (surround-avg);
    // Two narrow specular lobes on a slower change in transmitted
    // light. Fit luminance independently of the colour of the surroundings.
    float top = pow(saturate(-lens.w), 3) *
        smoothstep(0, .34, 1 - 2 * p.position.y / size.y);
    float bottom = pow(saturate(lens.w), 3);
    float z = max(0, d - .25);
    float lip = exp2(-4.3 * z * z);
    float inner = exp2(-.28 * z);
    float3 reflected = desktop.SampleLevel(bilinear, (p.position.xy + inset +
        float2(0, lens.w * 5 * scale)) / extent, 0).rgb;
    float3 tint = reflected - dot(reflected, luma);
    float3 chroma = ray - l;
    float side = saturate(1 - top - bottom);
    if (light > .5)
    {
        float3 upper = .765 + .235*l + .24*chroma + .06*tint;
        float3 lower = .60 + .40*l + .46*chroma + .06*tint;
        col += top * (.115 - .125*l) * inner;
        col += bottom * (.014 + .026 * lip) * inner;
        col = lerp(col, upper, top * lip);
        col = lerp(col, lower, bottom * lip);
        col = lerp(col, .51 + .30*l + .3*tint, side * lip);
    }
    else
    {
        // The neutral test ramp darkens slightly toward the upper edge.
        col -= top * .038 * exp2(-.055*z) * saturate(4 * l) * saturate(3 * (1 - l));
        col += (.061 * top + .063 * bottom) * exp2(-.88*z);
        col = lerp(col, .393 + .441*l + .68*chroma + .16*tint, top * lip);
        col = lerp(col, .346 + .72*l - .25*l*l + .85*chroma + .10*tint, bottom * lip);
        col = lerp(col, .30 + .38*avg + .28*tint, side * lip);
    }
    col = saturate(col);
    float threshold = frac(52.9829189 * frac(dot(p.position.xy, float2(.06711056,.00583715))));
    return floor(float4(col * coverage, coverage + outline) * 255 + threshold) / 255;
}


// The close control is a second lens above the capsule. Compose each tap
// from the desktop and the premultiplied glass, never from a captured HWND.
float3 behindClose(float2 at)
{
    float3 scene = desktop.SampleLevel(bilinear, (at + inset) / extent, 0).rgb;
    float pad = ceil(.5 * scale);
    float4 glass = field.SampleLevel(bilinear, (at + pad) / (size + 2 * pad), 0);
    return glass.rgb + (1 - glass.a) * scene;
}

float4 CloseLens(Pixel p) : SV_Target
{
    // Match Layer::closeBadge, including half-pixel rounding at fractional DPI.
    float2 halfExtent = .5 * size;
    float2 centre = floor(halfExtent - float2(110.5, 19) * scale + .5);
    float2 v = (p.position.xy - floor(15 * scale + .5)) / scale;
    float r = length(v);
    float2 n = v / max(.001, r);
    float major = max(abs(n.x),abs(n.y)), minor = min(abs(n.x),abs(n.y));
    float face = areaInside((9 - r) * scale, major, minor);
    float rim = areaInside((9.5 - r) * scale, major, minor) - face;
    float falloff = max(0, length(v - float2(0,1.6)) - 8);
    float shadow = .12 * exp(-.055 * falloff * falloff);
    float vertical = n.y * n.y;
    float opacity = face + rim * (.44 - (v.y < 0 ? .28 : .23) * vertical)
                   + (1 - rim - face) * shadow;
    if (face <= 0) return float4(0,0,0,opacity);

    // Mac text charts at 2x: displacement 6.2, 4.4, 2.9 px at radii 16,15,14.
    float bend = 5 * pow(saturate((r - 4.5) / 4.5), 2.12);
    float2 at = centre + (v - n * bend) * scale;
    float2 o = .37 * scale;
    float3 ray = .25 * (behindClose(at + o) + behindClose(at - o)
                  + behindClose(at + float2(o.x,-o.y)) + behindClose(at + float2(-o.x,o.y)));
    float lum = dot(ray, luma);
    float3 diffuse = blurMenu((centre + v * scale + inset) / extent, float2(0, 2 * scale / extent.y));
    float avg = dot(diffuse, luma);
    float3 chroma = ray - lum;
    float shine = vertical * smoothstep(7.7, 8.95, r);
    float3 col;
    if (light > .5)
    {
        col = .50 + .48 * lum + (.31 - .29 * lum) * (avg - lum) + .77 * chroma;
        col += .057 * exp2(-.72 * (9-r)) * vertical;
        col = lerp(col, .80 + .20 * lum + .24 * chroma, shine);
    }
    else
    {
        col = .18 + .79 * lum - .33 * lum * lum + .15 * (1 - lum) * (avg - lum) + .90 * chroma;
        col += (v.y < 0 ? .026 : .084) * exp2(-.65 * (9-r)) * vertical;
        col = lerp(col, .39 + .49 * lum + .55 * chroma, shine);
    }
    // The menu bar in the reference capture reflected the wallpaper.
    // Only the local scene can colour the specular edge.
    float3 reflected = desktop.SampleLevel(bilinear,
        (centre + (v + n * 5) * scale + inset) / extent, 0).rgb;
    col += (reflected - dot(reflected, luma)) * shine * (light > .5 ? .06 : .16);
    col *= 1 - (.025 + .055*light) * smoothstep(8.25,9,r);
    // Analytic coverage of two round-ended diagonal strokes.
    float2 arm = abs(v - float2(.135,.355));
    float strokeDistance = length(arm - min(2.95, (arm.x+arm.y)*.5));
    float ink = saturate(.5 + (.565 - strokeDistance) * scale * 1.05);
    col = lerp(col, light > .5 ? col * .50 : .55 + .45 * col, ink);
    return float4(saturate(col) * face, opacity);
}

// A deterministic local backdrop for cloaked visual tests. No desktop access.
float4 Pattern(Pixel p) : SV_Target
{
    float2 uv = (p.position.xy - inset) / size;
    float3 c = lerp(float3(.035,.43,.68), float3(.68,.77,.91), .38 * uv.y + .25 * uv.x);
    return float4(c + float3(.35,.15,.06) * saturate(1 - abs(uv.x - .83 + uv.y * .06) * 11), 1);
}

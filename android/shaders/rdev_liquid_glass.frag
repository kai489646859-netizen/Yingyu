// Aspect-correct convex liquid-glass capsule shader for Flutter Impeller
// `ui.ImageFilter.shader` (BackdropFilter).
//
// Features:
// - True pixel-space capsule SDF (no oval distortion on wide pills)
// - Zero Gaussian blur so navigation labels and icons stay razor-sharp
// - Subtle ~1.06x convex center magnification + strong liquid perimeter bend
// - 3-channel RGB chromatic dispersion along the curved bevel rim
// - Delicate specular Fresnel rim sheen and saturation boost
#version 460 core
#include <flutter/runtime_effect.glsl>

// Slots 0..1: bound texture size in physical pixels (auto-set by Impeller).
uniform vec2 uSize;
// Slots 2..3: capsule top-left origin in physical pixels (live-updated on drag).
uniform vec2 uOrigin;
// Slots 4..5: capsule dimensions in physical pixels.
uniform vec2 uButtonSize;
// Slot 6: refraction displacement scale.
uniform float uDisplacement;
// Slot 7: chromatic aberration intensity.
uniform float uAberration;
// Slot 8: backdrop saturation multiplier.
uniform float uSaturation;
// Slot 9: devicePixelRatio for pixel-accurate scaling.
uniform float uDpr;
// Slots 10..13: subtle optional crystal veil.
uniform vec4 uTint;

// Sampler 0: live backdrop texture (auto-bound by Impeller ImageFilter.shader).
uniform sampler2D uTexture;

out vec4 fragColor;

float capsuleSDF(vec2 p, vec2 halfSize, float radius) {
  vec2 q = abs(p) - (halfSize - vec2(radius));
  return min(max(q.x, q.y), 0.0) + length(max(q, vec2(0.0))) - radius;
}

vec3 applySaturation(vec3 rgb, float sat) {
  float luma = dot(rgb, vec3(0.2126, 0.7152, 0.0722));
  return clamp(mix(vec3(luma), rgb, sat), 0.0, 1.0);
}

void main() {
  vec2 fragCoord = FlutterFragCoord().xy;
  vec2 safeTexSize = max(uSize, vec2(1.0));
  vec2 safeBtnSize = max(uButtonSize, vec2(1.0));

  bool isFullTarget = abs(safeTexSize.x - safeBtnSize.x) > 4.0 ||
                      abs(safeTexSize.y - safeBtnSize.y) > 4.0;

  vec2 localPx = isFullTarget ? (fragCoord - uOrigin) : fragCoord;
  vec2 halfSize = safeBtnSize * 0.5;
  float radius = min(halfSize.x, halfSize.y);
  vec2 p = localPx - halfSize;

  // Signed distance inside the capsule (negative inside, 0 on border).
  float dist = capsuleSDF(p, halfSize, radius);
  float rimThickness = max(radius * 0.48, 7.5 * uDpr);
  // 0 in center, 1 right at the glass border.
  float rimRatio = clamp(1.0 + dist / rimThickness, 0.0, 1.0);

  // Compute smooth outward normal of the capsule in pixel space.
  vec2 innerHalf = max(halfSize - vec2(radius), vec2(0.001));
  vec2 clamped = clamp(p, -innerHalf, innerHalf);
  vec2 toEdge = p - clamped;
  float toEdgeLen = length(toEdge);
  vec2 normal = toEdgeLen > 0.001 ? (toEdge / toEdgeLen) : normalize(p + vec2(0.0001));

  // Smooth fade on outermost 1.2px to prevent border aliasing.
  float edgeFade = clamp(-dist / max(1.2 * uDpr, 1.0), 0.0, 1.0);

  // 1. Subtle convex crystal magnification in the center (~7.2% zoom toward center).
  vec2 centerZoomPx = -p * 0.072 * (1.0 - rimRatio * 0.55);

  // 2. Authentic thick-lens curved bevel refraction pulling text/icons inward
  //    along the perimeter dome (Snell-like steepening near the curved rim).
  float bendCurve = pow(rimRatio, 1.95) * edgeFade;
  float effScale = (uDisplacement * 0.58) * uDpr;
  vec2 rimBendPx = -normal * bendCurve * effScale;

  vec2 totalDispPx = centerZoomPx + rimBendPx;

  vec2 texUV = fragCoord / safeTexSize;
#ifdef IMPELLER_TARGET_OPENGLES
  texUV.y = 1.0 - texUV.y;
  vec2 dispUV = vec2(totalDispPx.x, -totalDispPx.y) / safeTexSize;
#else
  vec2 dispUV = totalDispPx / safeTexSize;
#endif

  // 3. Prismatic RGB chromatic dispersion concentrated along the curved bevel.
  float prismAmt = smoothstep(0.24, 0.98, rimRatio) * uAberration * 0.095;
  vec2 uvR = clamp(texUV + dispUV * (1.0 + prismAmt), vec2(0.001), vec2(0.999));
  vec2 uvG = clamp(texUV + dispUV, vec2(0.001), vec2(0.999));
  vec2 uvB = clamp(texUV + dispUV * (1.0 - prismAmt), vec2(0.001), vec2(0.999));

  vec3 glassRgb = vec3(
    texture(uTexture, uvR).r,
    texture(uTexture, uvG).g,
    texture(uTexture, uvB).b
  );

  // 4. Crisp optical clarity & saturation lift.
  glassRgb = applySaturation(glassRgb, uSaturation);

  // 5. Fresnel rim glow + gentle top-half convex specular sheen.
  float topLight = clamp((-p.y / max(halfSize.y, 1.0)) * 0.5 + 0.5, 0.0, 1.0);
  float rimSheen = smoothstep(0.55, 0.98, rimRatio) * 0.16 * (0.55 + 0.45 * topLight);
  glassRgb = clamp(glassRgb + vec3(rimSheen), 0.0, 1.0);

  // 6. Optional subtle crystal tint.
  if (uTint.a > 0.001) {
    glassRgb = mix(glassRgb, uTint.rgb, clamp(uTint.a, 0.0, 0.32));
  }

  fragColor = vec4(glassRgb, 1.0);
}

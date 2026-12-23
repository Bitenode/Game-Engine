#version 330 core

// Upsamples the half-resolution particle buffer onto the scene (bilinear).
// rgb = premultiplied particle radiance, a = remaining scene transmittance;
// drawn with blend One / SrcAlpha: scene = particles.rgb + scene * particles.a.

in vec2 vUV;

uniform sampler2D uParticles;

out vec4 FragColor;

void main()
{
    FragColor = texture(uParticles, vUV);
}

#version 330 core

// Upsamples the half-resolution atmosphere or cloud buffer onto the scene.
in vec2 vUV;
uniform sampler2D uSkyHalf;
out vec4 FragColor;

void main()
{
    FragColor = texture(uSkyHalf, vUV);
}

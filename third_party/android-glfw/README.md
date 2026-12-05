# Jay Android GLFW bridge

Jay builds GLFW 3.4 from the upstream `glfw/glfw` source at commit
`7b6aead9fb88b3623e3b3725ebb42670cbe4c579` and applies `jay-android.patch`.
The patch connects GLFW's EGL-capable Null backend to Jay's owned Android
`SurfaceView` and touch-input bridge. It does not contain or call another
Minecraft launcher.

`android-egl-es.patch` keeps Minecraft's desktop OpenGL-facing GLFW contract,
selecting an Android-compatible EGL configuration. GLFW requests the desktop
API and version from MobileGlues, which creates the backing GLES context.
Binding GLES directly here makes LWJGL omit desktop entry points such as
`glGetUniformBlockIndex` on GLES 3.0 devices.

`ime-callbacks.patch` implements the GLFW IME callback registration and input
mode used by Minecraft 26.2. Android's text editor handles composition and
sends committed characters through the existing input bridge.

GLFW is distributed under the zlib/libpng license in `LICENSE.md`. The Jay
patch is part of Jay and is distributed under Jay's MIT license.

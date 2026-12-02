// CUDA kernel: BGRA texture → NV12 planar conversion
// BT.601 color space conversion with 4:2:0 chroma subsampling
// Compiled with: nvcc -ptx -o cuda_bgra_to_nv12.ptx src/cuda_bgra_to_nv12.cu

extern "C" __global__ void bgra_to_nv12(
    const unsigned char* __restrict__ bgra,  // Input: BGRA pixels (row-major, 4 bytes/pixel)
    unsigned char* __restrict__ nv12_y,       // Output: Y plane
    unsigned char* __restrict__ nv12_uv,      // Output: UV plane (interleaved U,V pairs)
    int width,
    int height,
    int bgra_pitch,    // BGRA row stride in bytes
    int y_pitch,       // Y plane row stride in bytes
    int uv_pitch       // UV plane row stride in bytes
) {
    int x = blockIdx.x * blockDim.x + threadIdx.x;
    int y = blockIdx.y * blockDim.y + threadIdx.y;

    if (x >= width || y >= height) return;

    // Read BGRA pixel
    int bgra_idx = y * bgra_pitch + x * 4;
    unsigned char b = bgra[bgra_idx + 0];
    unsigned char g = bgra[bgra_idx + 1];
    unsigned char r = bgra[bgra_idx + 2];
    // alpha ignored

    // BT.601 RGB→YCbCr conversion (studio swing)
    //   Y  =  0.257*R + 0.504*G + 0.098*B + 16
    //   Cb = -0.148*R - 0.291*G + 0.439*B + 128
    //   Cr =  0.439*R - 0.368*G - 0.071*B + 128
    // Using fixed-point (<<16) for speed:
    int y_val = ((16843 * r + 33030 * g + 6423 * b + 32768) >> 16) + 16;
    nv12_y[y * y_pitch + x] = (unsigned char)(y_val < 16 ? 16 : (y_val > 235 ? 235 : y_val));

    // Chroma at half resolution (2x2 block → 1 UV pair)
    if ((x & 1) == 0 && (y & 1) == 0) {
        // Average 2x2 block for chroma
        int sum_r = r, sum_g = g, sum_b = b;
        int count = 1;

        if (x + 1 < width) {
            int idx = y * bgra_pitch + (x + 1) * 4;
            sum_b += bgra[idx + 0]; sum_g += bgra[idx + 1]; sum_r += bgra[idx + 2];
            count++;
        }
        if (y + 1 < height) {
            int idx = (y + 1) * bgra_pitch + x * 4;
            sum_b += bgra[idx + 0]; sum_g += bgra[idx + 1]; sum_r += bgra[idx + 2];
            count++;
        }
        if (x + 1 < width && y + 1 < height) {
            int idx = (y + 1) * bgra_pitch + (x + 1) * 4;
            sum_b += bgra[idx + 0]; sum_g += bgra[idx + 1]; sum_r += bgra[idx + 2];
            count++;
        }

        int avg_r = sum_r / count;
        int avg_g = sum_g / count;
        int avg_b = sum_b / count;

        int cb = ((-9699 * avg_r - 19071 * avg_g + 28770 * avg_b + 32768) >> 16) + 128;
        int cr = ((28770 * avg_r - 24117 * avg_g - 4653 * avg_b + 32768) >> 16) + 128;

        int uv_idx = (y / 2) * uv_pitch + (x / 2) * 2;
        nv12_uv[uv_idx + 0] = (unsigned char)(cb < 16 ? 16 : (cb > 240 ? 240 : cb));
        nv12_uv[uv_idx + 1] = (unsigned char)(cr < 16 ? 16 : (cr > 240 ? 240 : cr));
    }
}

// RGBA variant for GL textures (GL_RGBA format: R=0, G=1, B=2, A=3)
extern "C" __global__ void rgba_to_nv12(
    const unsigned char* __restrict__ rgba,  // Input: RGBA pixels (from GL texture via cuMemcpy2D)
    unsigned char* __restrict__ nv12_y,
    unsigned char* __restrict__ nv12_uv,
    int width,
    int height,
    int rgba_pitch,    // RGBA row stride in bytes
    int y_pitch,
    int uv_pitch
) {
    int x = blockIdx.x * blockDim.x + threadIdx.x;
    int y = blockIdx.y * blockDim.y + threadIdx.y;

    if (x >= width || y >= height) return;

    int rgba_idx = y * rgba_pitch + x * 4;
    unsigned char r = rgba[rgba_idx + 0];
    unsigned char g = rgba[rgba_idx + 1];
    unsigned char b = rgba[rgba_idx + 2];

    int y_val = ((16843 * r + 33030 * g + 6423 * b + 32768) >> 16) + 16;
    nv12_y[y * y_pitch + x] = (unsigned char)(y_val < 16 ? 16 : (y_val > 235 ? 235 : y_val));

    if ((x & 1) == 0 && (y & 1) == 0) {
        int sum_r = r, sum_g = g, sum_b = b;
        int count = 1;

        if (x + 1 < width) {
            int idx = y * rgba_pitch + (x + 1) * 4;
            sum_r += rgba[idx + 0]; sum_g += rgba[idx + 1]; sum_b += rgba[idx + 2];
            count++;
        }
        if (y + 1 < height) {
            int idx = (y + 1) * rgba_pitch + x * 4;
            sum_r += rgba[idx + 0]; sum_g += rgba[idx + 1]; sum_b += rgba[idx + 2];
            count++;
        }
        if (x + 1 < width && y + 1 < height) {
            int idx = (y + 1) * rgba_pitch + (x + 1) * 4;
            sum_r += rgba[idx + 0]; sum_g += rgba[idx + 1]; sum_b += rgba[idx + 2];
            count++;
        }

        int avg_r = sum_r / count;
        int avg_g = sum_g / count;
        int avg_b = sum_b / count;

        int cb = ((-9699 * avg_r - 19071 * avg_g + 28770 * avg_b + 32768) >> 16) + 128;
        int cr = ((28770 * avg_r - 24117 * avg_g - 4653 * avg_b + 32768) >> 16) + 128;

        int uv_idx = (y / 2) * uv_pitch + (x / 2) * 2;
        nv12_uv[uv_idx + 0] = (unsigned char)(cb < 16 ? 16 : (cb > 240 ? 240 : cb));
        nv12_uv[uv_idx + 1] = (unsigned char)(cr < 16 ? 16 : (cr > 240 ? 240 : cr));
    }
}

// RGBA linear memory variant with Y-flip (for GL→video: GL is bottom-up, video is top-down)
// Reads from flipped Y in source, writes top-down NV12
extern "C" __global__ void rgba_to_nv12_flip(
    const unsigned char* __restrict__ rgba,
    unsigned char* __restrict__ nv12_y,
    unsigned char* __restrict__ nv12_uv,
    int width,
    int height,
    int rgba_pitch,
    int y_pitch,
    int uv_pitch
) {
    int x = blockIdx.x * blockDim.x + threadIdx.x;
    int y = blockIdx.y * blockDim.y + threadIdx.y;

    if (x >= width || y >= height) return;

    // Read from flipped Y (GL renders bottom-up, video needs top-down)
    int src_y = height - 1 - y;
    int rgba_idx = src_y * rgba_pitch + x * 4;
    unsigned char r = rgba[rgba_idx + 0];
    unsigned char g = rgba[rgba_idx + 1];
    unsigned char b = rgba[rgba_idx + 2];

    int y_val = ((16843 * r + 33030 * g + 6423 * b + 32768) >> 16) + 16;
    nv12_y[y * y_pitch + x] = (unsigned char)(y_val < 16 ? 16 : (y_val > 235 ? 235 : y_val));

    if ((x & 1) == 0 && (y & 1) == 0) {
        int sum_r = r, sum_g = g, sum_b = b;
        int count = 1;

        if (x + 1 < width) {
            int idx = src_y * rgba_pitch + (x + 1) * 4;
            sum_r += rgba[idx + 0]; sum_g += rgba[idx + 1]; sum_b += rgba[idx + 2];
            count++;
        }
        if (src_y - 1 >= 0) {
            int idx = (src_y - 1) * rgba_pitch + x * 4;
            sum_r += rgba[idx + 0]; sum_g += rgba[idx + 1]; sum_b += rgba[idx + 2];
            count++;
        }
        if (x + 1 < width && src_y - 1 >= 0) {
            int idx = (src_y - 1) * rgba_pitch + (x + 1) * 4;
            sum_r += rgba[idx + 0]; sum_g += rgba[idx + 1]; sum_b += rgba[idx + 2];
            count++;
        }

        int avg_r = sum_r / count;
        int avg_g = sum_g / count;
        int avg_b = sum_b / count;

        int cb = ((-9699 * avg_r - 19071 * avg_g + 28770 * avg_b + 32768) >> 16) + 128;
        int cr = ((28770 * avg_r - 24117 * avg_g - 4653 * avg_b + 32768) >> 16) + 128;

        int uv_idx = (y / 2) * uv_pitch + (x / 2) * 2;
        nv12_uv[uv_idx + 0] = (unsigned char)(cb < 16 ? 16 : (cb > 240 ? 240 : cb));
        nv12_uv[uv_idx + 1] = (unsigned char)(cr < 16 ? 16 : (cr > 240 ? 240 : cr));
    }
}

// Variant that reads from a CUDA array (mapped from GL texture) instead of linear memory
// NOTE: GL_RGBA format — surf2Dread returns {R, G, B, A}
extern "C" __global__ void rgba_array_to_nv12(
    cudaSurfaceObject_t rgba_surf,  // Input: surface object wrapping mapped GL texture (RGBA format)
    unsigned char* __restrict__ nv12_y,
    unsigned char* __restrict__ nv12_uv,
    int width,
    int height,
    int y_pitch,
    int uv_pitch
) {
    int x = blockIdx.x * blockDim.x + threadIdx.x;
    int y = blockIdx.y * blockDim.y + threadIdx.y;

    if (x >= width || y >= height) return;

    // Read RGBA pixel from surface (GL_RGBA format: x=R, y=G, z=B, w=A)
    uchar4 px;
    surf2Dread(&px, rgba_surf, x * 4, y);
    unsigned char r = px.x;
    unsigned char g = px.y;
    unsigned char b = px.z;

    int y_val = ((16843 * r + 33030 * g + 6423 * b + 32768) >> 16) + 16;
    nv12_y[y * y_pitch + x] = (unsigned char)(y_val < 16 ? 16 : (y_val > 235 ? 235 : y_val));

    if ((x & 1) == 0 && (y & 1) == 0) {
        int sum_r = r, sum_g = g, sum_b = b;
        int count = 1;

        if (x + 1 < width) {
            uchar4 p1; surf2Dread(&p1, rgba_surf, (x + 1) * 4, y);
            sum_r += p1.x; sum_g += p1.y; sum_b += p1.z; count++;
        }
        if (y + 1 < height) {
            uchar4 p2; surf2Dread(&p2, rgba_surf, x * 4, y + 1);
            sum_r += p2.x; sum_g += p2.y; sum_b += p2.z; count++;
        }
        if (x + 1 < width && y + 1 < height) {
            uchar4 p3; surf2Dread(&p3, rgba_surf, (x + 1) * 4, y + 1);
            sum_r += p3.x; sum_g += p3.y; sum_b += p3.z; count++;
        }

        int avg_r = sum_r / count;
        int avg_g = sum_g / count;
        int avg_b = sum_b / count;

        int cb = ((-9699 * avg_r - 19071 * avg_g + 28770 * avg_b + 32768) >> 16) + 128;
        int cr = ((28770 * avg_r - 24117 * avg_g - 4653 * avg_b + 32768) >> 16) + 128;

        int uv_idx = (y / 2) * uv_pitch + (x / 2) * 2;
        nv12_uv[uv_idx + 0] = (unsigned char)(cb < 16 ? 16 : (cb > 240 ? 240 : cb));
        nv12_uv[uv_idx + 1] = (unsigned char)(cr < 16 ? 16 : (cr > 240 ? 240 : cr));
    }
}

// Variant with Y-flip for GL→video conversion (GL is bottom-up, video is top-down)
// Reads from flipped Y coordinate in surface, writes top-down NV12
extern "C" __global__ void rgba_array_to_nv12_flip(
    cudaSurfaceObject_t rgba_surf,
    unsigned char* __restrict__ nv12_y,
    unsigned char* __restrict__ nv12_uv,
    int width,
    int height,
    int y_pitch,
    int uv_pitch
) {
    int x = blockIdx.x * blockDim.x + threadIdx.x;
    int y = blockIdx.y * blockDim.y + threadIdx.y;

    if (x >= width || y >= height) return;

    // Read from flipped Y (GL renders bottom-up, video needs top-down)
    int src_y = height - 1 - y;

    uchar4 px;
    surf2Dread(&px, rgba_surf, x * 4, src_y);
    unsigned char r = px.x;
    unsigned char g = px.y;
    unsigned char b = px.z;

    int y_val = ((16843 * r + 33030 * g + 6423 * b + 32768) >> 16) + 16;
    nv12_y[y * y_pitch + x] = (unsigned char)(y_val < 16 ? 16 : (y_val > 235 ? 235 : y_val));

    if ((x & 1) == 0 && (y & 1) == 0) {
        int sum_r = r, sum_g = g, sum_b = b;
        int count = 1;

        if (x + 1 < width) {
            uchar4 p1; surf2Dread(&p1, rgba_surf, (x + 1) * 4, src_y);
            sum_r += p1.x; sum_g += p1.y; sum_b += p1.z; count++;
        }
        if (src_y - 1 >= 0) {
            uchar4 p2; surf2Dread(&p2, rgba_surf, x * 4, src_y - 1);
            sum_r += p2.x; sum_g += p2.y; sum_b += p2.z; count++;
        }
        if (x + 1 < width && src_y - 1 >= 0) {
            uchar4 p3; surf2Dread(&p3, rgba_surf, (x + 1) * 4, src_y - 1);
            sum_r += p3.x; sum_g += p3.y; sum_b += p3.z; count++;
        }

        int avg_r = sum_r / count;
        int avg_g = sum_g / count;
        int avg_b = sum_b / count;

        int cb = ((-9699 * avg_r - 19071 * avg_g + 28770 * avg_b + 32768) >> 16) + 128;
        int cr = ((28770 * avg_r - 24117 * avg_g - 4653 * avg_b + 32768) >> 16) + 128;

        int uv_idx = (y / 2) * uv_pitch + (x / 2) * 2;
        nv12_uv[uv_idx + 0] = (unsigned char)(cb < 16 ? 16 : (cb > 240 ? 240 : cb));
        nv12_uv[uv_idx + 1] = (unsigned char)(cr < 16 ? 16 : (cr > 240 ? 240 : cr));
    }
}

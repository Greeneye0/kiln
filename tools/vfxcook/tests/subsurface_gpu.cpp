// SPDX-License-Identifier: MIT
// Additional image operations just for the DeferredLighting test. The VFX runner's storage
// images have no transfer usage. Give these outputs both, for a known initial value and readback.
#include "../../../native/services/vfx/shaders/gpu/vfxgpu.cpp"

extern "C" int skin_target(uint32_t w, uint32_t h, int format, uint32_t stride)
{
    ALIVE();
    Image im;
    im.format = VkFormat(format);
    im.w = w;
    im.h = h;
    im.bytes = stride;
    VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ci.imageType = VK_IMAGE_TYPE_2D;
    ci.format = im.format;
    ci.extent = {w, h, 1};
    ci.mipLevels = ci.arrayLayers = 1;
    ci.samples = VK_SAMPLE_COUNT_1_BIT;
    ci.usage = VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    CHECK(vkCreateImage(g_dev, &ci, nullptr, &im.img), "storage image");
    VkMemoryRequirements mr{};
    vkGetImageMemoryRequirements(g_dev, im.img, &mr);
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = mr.size;
    ai.memoryTypeIndex = memType(mr.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, 0);
    CHECK(vkAllocateMemory(g_dev, &ai, nullptr, &im.mem), "storage memory");
    CHECK(vkBindImageMemory(g_dev, im.img, im.mem, 0), "bind storage");
    VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    vi.image = im.img;
    vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vi.format = im.format;
    vi.subresourceRange = {im.aspect, 0, 1, 0, 1};
    CHECK(vkCreateImageView(g_dev, &vi, nullptr, &im.view), "storage view");
    g_images.push_back(im);
    return int(g_images.size()) - 1;
}

extern "C" void skin_cmd_clear(int id)
{
    moveImage(id, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, false);
    VkImageSubresourceRange range{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkClearColorValue value{{0.125f, 0.125f, 0.125f, 0.125f}};
    vkCmdClearColorImage(g_cmd, g_images[id].img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &value, 1, &range);
    moveImage(id, VK_IMAGE_LAYOUT_GENERAL, true);
}

// Every dispatch and upload has completed its fence before we release the previous picture.
extern "C" void skin_release(int id)
{
    Image& im = g_images[id];
    vkDestroyImageView(g_dev, im.view, nullptr);
    vkDestroyImage(g_dev, im.img, nullptr);
    vkFreeMemory(g_dev, im.mem, nullptr);
    im = Image{};
}

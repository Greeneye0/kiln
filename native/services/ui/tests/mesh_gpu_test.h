// SPDX-License-Identifier: MIT
// Called by render_texture_gpu_test on its real Vulkan 1.1 device with validation enabled.
// No game graph here. Check the actual shader pair, vertex format, descriptor type and blend.
#pragma once
#include "../mesh_recorder.h"
#include "../shaders/mesh_spv.h"

namespace mesh_test {
template<class Allocate>
void draw(VkDevice d, VkQueue queue, VkCommandBuffer cb, VkDescriptorPool pool, VkDescriptorSetLayout layout, Allocate allocate) {
    using namespace kui::mesh;
    constexpr uint32_t side = 16;
    const VkExtent2D size{side,side};
    constexpr VkFormat linear = VK_FORMAT_R16G16B16A16_SFLOAT;
    VkMemoryRequirements req{};
    const VkImageSubresourceRange one{VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1};
    struct Picture { VkImage image; VkImageView view; VkDeviceMemory ram; };
    const auto make = [&](VkFormat format, uint32_t dim, VkImageUsageFlags usage) {
        Picture p{};
        VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, nullptr, 0, VK_IMAGE_TYPE_2D,format,{dim,dim,1},1,1,
                             VK_SAMPLE_COUNT_1_BIT,VK_IMAGE_TILING_OPTIMAL,usage};
        OK(vkCreateImage(d,&ci,nullptr,&p.image));
        vkGetImageMemoryRequirements(d,p.image,&req);
        p.ram = allocate(req,VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        OK(vkBindImageMemory(d,p.image,p.ram,0));
        VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,nullptr,0,p.image,VK_IMAGE_VIEW_TYPE_2D,format,{},one};
        OK(vkCreateImageView(d,&vi,nullptr,&p.view));
        return p;
    };
    auto dst = make(linear,side,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT);
    auto src = make(VK_FORMAT_R8G8B8A8_UNORM,2,VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_TRANSFER_DST_BIT);
    VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,nullptr,0,4096,
                          VK_BUFFER_USAGE_VERTEX_BUFFER_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    VkBuffer buffer{};
    OK(vkCreateBuffer(d,&bi,nullptr,&buffer));
    vkGetBufferMemoryRequirements(d,buffer,&req);
    auto mem = allocate(req,VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT|VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    OK(vkBindBufferMemory(d,buffer,mem,0));
    void* data{};
    OK(vkMapMemory(d,mem,0,4096,0,&data));
    const Vertex verts[]{{{-1,-1,0,1},{0,0},{1,1,1,0.5f}},{{3,-1,0,1},{2,0},{1,1,1,0.5f}},
                         {{-1,3,0,1},{0,2},{1,1,1,0.5f}}};
    std::memcpy(data,verts,sizeof verts);
    VkDescriptorSetAllocateInfo ai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,nullptr,pool,1,&layout};
    VkDescriptorSet set{};
    OK(vkAllocateDescriptorSets(d,&ai,&set));
    VkDescriptorImageInfo info{VK_NULL_HANDLE,src.view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
    VkWriteDescriptorSet write{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,nullptr,set,0,0,1,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,&info};
    vkUpdateDescriptorSets(d,1,&write,0,nullptr);
    VkPipelineLayoutCreateInfo li{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,nullptr,0,1,&layout};
    VkPipelineLayout pl{};
    OK(vkCreatePipelineLayout(d,&li,nullptr,&pl));
    VkAttachmentDescription color{0,linear,VK_SAMPLE_COUNT_1_BIT,VK_ATTACHMENT_LOAD_OP_CLEAR,VK_ATTACHMENT_STORE_OP_STORE,
        VK_ATTACHMENT_LOAD_OP_DONT_CARE,VK_ATTACHMENT_STORE_OP_DONT_CARE,VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL};
    VkAttachmentReference ref{0,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub{0,VK_PIPELINE_BIND_POINT_GRAPHICS,0,nullptr,1,&ref};
    VkSubpassDependency dep{0,VK_SUBPASS_EXTERNAL,VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,VK_PIPELINE_STAGE_TRANSFER_BIT,
                            VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,VK_ACCESS_TRANSFER_READ_BIT};
    VkRenderPassCreateInfo pi{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,nullptr,0,1,&color,1,&sub,1,&dep};
    VkRenderPass pass{};
    OK(vkCreateRenderPass(d,&pi,nullptr,&pass));
    VkFramebufferCreateInfo fi{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,nullptr,0,pass,1,&dst.view,side,side,1};
    VkFramebuffer fb{};
    OK(vkCreateFramebuffer(d,&fi,nullptr,&fb));
    auto stage = [&](VkShaderStageFlagBits which, std::span<const uint32_t> words) {
        VkShaderModuleCreateInfo ci{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,nullptr,0,words.size_bytes(),words.data()};
        VkPipelineShaderStageCreateInfo s{VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,nullptr,0,which,VK_NULL_HANDLE,"main"};
        OK(vkCreateShaderModule(d,&ci,nullptr,&s.module));
        return s;
    };
    VkPipelineShaderStageCreateInfo shaders[]{stage(VK_SHADER_STAGE_VERTEX_BIT,kVertex), stage(VK_SHADER_STAGE_FRAGMENT_BIT,kFragment)};
    VkVertexInputBindingDescription vb{0,sizeof(Vertex),VK_VERTEX_INPUT_RATE_VERTEX};
    VkVertexInputAttributeDescription a[]{{0,0,VK_FORMAT_R32G32B32A32_SFLOAT,offsetof(Vertex,clip)},
        {1,0,VK_FORMAT_R32G32_SFLOAT,offsetof(Vertex,uv)},{2,0,VK_FORMAT_R32G32B32A32_SFLOAT,offsetof(Vertex,tint)}};
    VkPipelineVertexInputStateCreateInfo input{VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,nullptr,0,1,&vb,3,a};
    VkPipelineInputAssemblyStateCreateInfo ia{VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,nullptr,0,
                                                VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport viewport{0,0,float(side),float(side),0,1};
    VkRect2D rect{{},size};
    VkPipelineViewportStateCreateInfo vp{VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,nullptr,0,1,&viewport,1,&rect};
    VkPipelineRasterizationStateCreateInfo rs{VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rs.lineWidth=1;
    VkPipelineMultisampleStateCreateInfo ms{VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,nullptr,0,VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState blend{VK_TRUE,VK_BLEND_FACTOR_ONE,VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA,VK_BLEND_OP_ADD,
                                              VK_BLEND_FACTOR_ONE,VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA,VK_BLEND_OP_ADD,15};
    VkPipelineColorBlendStateCreateInfo bs{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,nullptr,0,VK_FALSE,{},1,&blend};
    VkGraphicsPipelineCreateInfo pipe{VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,nullptr,0,2,shaders,&input,&ia,nullptr,
                                      &vp,&rs,&ms,nullptr,&bs,nullptr,pl,pass};
    VkPipeline pipeline{};
    OK(vkCreateGraphicsPipelines(d,VK_NULL_HANDLE,1,&pipe,nullptr,&pipeline));
    for (int frame : {0,1}) {
        VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        OK(vkBeginCommandBuffer(cb,&begin));
        VkImageMemoryBarrier b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,nullptr,0,VK_ACCESS_TRANSFER_WRITE_BIT,
            VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_QUEUE_FAMILY_IGNORED,VK_QUEUE_FAMILY_IGNORED,src.image,one};
        vkCmdPipelineBarrier(cb,VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,VK_PIPELINE_STAGE_TRANSFER_BIT,0,0,nullptr,0,nullptr,1,&b);
        VkClearColorValue pixels{{float(!frame),float(frame),0,1}};
        vkCmdClearColorImage(cb,src.image,b.newLayout,&pixels,1,&one);
        b.oldLayout=b.newLayout; b.newLayout=VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        b.srcAccessMask=VK_ACCESS_TRANSFER_WRITE_BIT; b.dstAccessMask=VK_ACCESS_SHADER_READ_BIT;
        vkCmdPipelineBarrier(cb,VK_PIPELINE_STAGE_TRANSFER_BIT,VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,0,0,nullptr,0,nullptr,1,&b);
        VkClearValue bg{};
        bg.color.float32[2]=bg.color.float32[3]=1;
        VkRenderPassBeginInfo pass_info{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,nullptr,pass,fb,rect,1,&bg};
        vkCmdBeginRenderPass(cb,&pass_info,VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(cb,VK_PIPELINE_BIND_POINT_GRAPHICS,pipeline);
        vkCmdBindDescriptorSets(cb,VK_PIPELINE_BIND_POINT_GRAPHICS,pl,0,1,&set,0,nullptr);
        const VkDeviceSize offset=0;
        vkCmdBindVertexBuffers(cb,0,1,&buffer,&offset);
        vkCmdDraw(cb,3,1,0,0);
        vkCmdEndRenderPass(cb);
        VkBufferImageCopy copy{256,0,0,{VK_IMAGE_ASPECT_COLOR_BIT,0,0,1},{},{side,side,1}};
        vkCmdCopyImageToBuffer(cb,dst.image,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,buffer,1,&copy);
        OK(vkEndCommandBuffer(cb));
        VkSubmitInfo submit{VK_STRUCTURE_TYPE_SUBMIT_INFO,nullptr,0,nullptr,nullptr,1,&cb};
        OK(vkQueueSubmit(queue,1,&submit,VK_NULL_HANDLE));
        OK(vkQueueWaitIdle(queue)); // test harness only
        for (unsigned n=0;n<side*side;++n) {
            auto* rgba=static_cast<const uint16_t*>(data)+128+n*4;
            REQUIRE(rgba[frame] == 0x3800 && rgba[1-frame] == 0 && rgba[2] == 0x3800 && rgba[3] == 0x3c00);
        }
    }
    OK(vkResetCommandBuffer(cb,0));
    vkDestroyPipeline(d,pipeline,nullptr);
    for (auto s : shaders) vkDestroyShaderModule(d,s.module,nullptr);
    vkDestroyFramebuffer(d,fb,nullptr);
    vkDestroyRenderPass(d,pass,nullptr);
    vkDestroyPipelineLayout(d,pl,nullptr);
    OK(vkFreeDescriptorSets(d,pool,1,&set));
    vkUnmapMemory(d,mem);
    vkDestroyBuffer(d,buffer,nullptr);
    vkFreeMemory(d,mem,nullptr);
    for (auto p : {src,dst}) {
        vkDestroyImageView(d,p.view,nullptr);
        vkDestroyImage(d,p.image,nullptr);
        vkFreeMemory(d,p.ram,nullptr);
    }
    std::puts("mesh_gpu: two RGBA16F blends, replacement and 512 pixel checks passed");
}
} // namespace mesh_test

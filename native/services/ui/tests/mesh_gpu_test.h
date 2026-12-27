// SPDX-License-Identifier: MIT
// Called by render_texture_gpu_test on its real Vulkan 1.1 device with validation enabled.
// No game graph here. Check the actual shader pair, vertex format, descriptor type and blend.
#pragma once
#include "../mesh_recorder.h"
#include "../shaders/mesh_spv.h"

namespace mesh_test {
template<class Allocate>
void draw(VkDevice d, VkQueue queue, VkCommandBuffer cb, VkDescriptorPool pool, VkDescriptorSetLayout layout,
          Allocate allocate, kui::mesh::Pass mode = kui::mesh::Pass::colour, unsigned variant=0) {
    using namespace kui::mesh;
    constexpr uint32_t side = 16;
    const VkExtent2D size{side,side};
    const bool motion=mode==Pass::motion, depth=mode==Pass::write, sampled=motion || mode==Pass::test;
    const bool ground=variant==1, animated=variant==3;
    Source source{};
    source.depth=sampled;
    source.ground=ground;
    if (animated) source.vertex={1};
    else if (!ground) { source.vertex={4,6}; source.fragment={21,16}; }
    auto program=variant ? cook::make(source,1) : nullptr;
    REQUIRE(!variant || program);
    const VkFormat linear=motion ? VK_FORMAT_R16G16_SNORM : depth ? VK_FORMAT_D32_SFLOAT : VK_FORMAT_R16G16B16A16_SFLOAT;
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
        if (format==VK_FORMAT_D32_SFLOAT) vi.subresourceRange.aspectMask=VK_IMAGE_ASPECT_DEPTH_BIT;
        OK(vkCreateImageView(d,&vi,nullptr,&p.view));
        return p;
    };
    auto dst = make(linear,side,(depth ? VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT :
        VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT)|VK_IMAGE_USAGE_TRANSFER_SRC_BIT);
    auto src = make(VK_FORMAT_R8G8B8A8_UNORM,2,VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_TRANSFER_DST_BIT);
    Picture scene{};
    if (sampled) {
        scene=make(VK_FORMAT_R32_SFLOAT,side,VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_TRANSFER_DST_BIT);
        VkDescriptorSetLayoutBinding bindings[]{{0,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,1,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr},
                                              {1,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,1,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr}};
        VkDescriptorSetLayoutCreateInfo l{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,nullptr,0,2,bindings};
        OK(vkCreateDescriptorSetLayout(d,&l,nullptr,&layout));
    }
    VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,nullptr,0,4096,
                          VK_BUFFER_USAGE_VERTEX_BUFFER_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT|VK_BUFFER_USAGE_TRANSFER_SRC_BIT};
    VkBuffer buffer{};
    OK(vkCreateBuffer(d,&bi,nullptr,&buffer));
    vkGetBufferMemoryRequirements(d,buffer,&req);
    auto mem = allocate(req,VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT|VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    OK(vkBindBufferMemory(d,buffer,mem,0));
    void* data{};
    OK(vkMapMemory(d,mem,0,4096,0,&data));
    Vertex verts[]{{{-1,-1,0,1},{0,0},{1,1,1,0.5f}},{{3,-1,0,1},{2,0},{1,1,1,0.5f}},
                         {{-1,3,0,1},{0,2},{1,1,1,0.5f}}};
    for (auto& v : verts) {
        v.clip[2]=.5f;
        if (motion || depth) v.tint[3]=1;
        if (motion) { v.tint[0]=v.clip[0]+.25f; v.tint[1]=v.clip[1]; }
    }
    std::memcpy(data,verts,sizeof verts);
    // Two columns, opaque red and green. The readback at 256 ends before this range.
    const uint32_t stripes[]{0xff0000ff,0xff00ff00,0xff0000ff,0xff00ff00};
    std::memcpy(static_cast<uint8_t*>(data)+3072,stripes,sizeof stripes);
    VkDescriptorSetAllocateInfo ai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,nullptr,pool,1,&layout};
    VkDescriptorSet set{};
    OK(vkAllocateDescriptorSets(d,&ai,&set));
    VkDescriptorImageInfo info{VK_NULL_HANDLE,src.view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
    VkWriteDescriptorSet write{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,nullptr,set,0,0,1,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,&info};
    vkUpdateDescriptorSets(d,1,&write,0,nullptr);
    if (sampled) {
        info.imageView=scene.view;
        write.dstBinding=1;
        vkUpdateDescriptorSets(d,1,&write,0,nullptr);
    }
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
    if (depth) {
        ref.layout=VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
        sub.colorAttachmentCount=0;
        sub.pDepthStencilAttachment=&ref;
        dep.srcStageMask=VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
        dep.srcAccessMask=VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
    }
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
    std::span<const uint32_t> frag=kFragment;
    if (motion) frag=kMotion;
    if (depth) frag=kWriteDepth;
    if (mode==Pass::test) frag=kTestDepth;
    std::span<const uint32_t> vert=kVertex;
    if (program) { vert=program->vertex; frag=program->fragment; }
    VkPipelineShaderStageCreateInfo shaders[]{stage(VK_SHADER_STAGE_VERTEX_BIT,vert), stage(VK_SHADER_STAGE_FRAGMENT_BIT,frag)};
    VkVertexInputBindingDescription vb{0,uint32_t(program ? sizeof(MaterialVertex) : sizeof(Vertex)),VK_VERTEX_INPUT_RATE_VERTEX};
    VkVertexInputAttributeDescription a[]{{0,0,VK_FORMAT_R32G32B32A32_SFLOAT,offsetof(Vertex,clip)},
        {1,0,VK_FORMAT_R32G32_SFLOAT,offsetof(Vertex,uv)},{2,0,VK_FORMAT_R32G32B32A32_SFLOAT,offsetof(Vertex,tint)},
        {3,0,VK_FORMAT_R32G32B32A32_SFLOAT,offsetof(MaterialVertex,parameters)},
        {4,0,VK_FORMAT_R32G32B32A32_SFLOAT,offsetof(MaterialVertex,frame)}};
    VkPipelineVertexInputStateCreateInfo input{VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,nullptr,0,1,&vb,program ? 5u : 3u,a};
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
    if (ground) blend={VK_TRUE,VK_BLEND_FACTOR_DST_COLOR,VK_BLEND_FACTOR_ONE,VK_BLEND_OP_ADD,
                       VK_BLEND_FACTOR_ZERO,VK_BLEND_FACTOR_ONE,VK_BLEND_OP_ADD,15};
    VkGraphicsPipelineCreateInfo pipe{VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,nullptr,0,2,shaders,&input,&ia,nullptr,
                                      &vp,&rs,&ms,nullptr,&bs,nullptr,pl,pass};
    VkPipelineDepthStencilStateCreateInfo ds{VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,nullptr,0,
                                             VK_TRUE,VK_TRUE,VK_COMPARE_OP_GREATER_OR_EQUAL};
    if (depth) { pipe.pDepthStencilState=&ds; bs.attachmentCount=0; }
    if (motion) {
        blend.blendEnable=VK_FALSE;
        viewport.y=float(side);
        viewport.height=-float(side);
    }
    VkPipeline pipeline{};
    OK(vkCreateGraphicsPipelines(d,VK_NULL_HANDLE,1,&pipe,nullptr,&pipeline));
    for (int frame : {0,1}) {
        if (program) for (int i=0;i<3;++i) {
            MaterialVertex v{verts[i],{.5f,.5f,ground ? 1.f : .5f,1},{frame ? 1.f : 2.f,0,.25f,0}};
            if (animated) {
                v.vertex.uv[0]=.25f;
                v.parameters={frame ? 0.f : .5f,0,0,0};
                v.frame[0]=1;
            }
            std::memcpy(static_cast<uint8_t*>(data)+i*sizeof v,&v,sizeof v);
        }
        VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        OK(vkBeginCommandBuffer(cb,&begin));
        VkImageMemoryBarrier b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,nullptr,0,VK_ACCESS_TRANSFER_WRITE_BIT,
            VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_QUEUE_FAMILY_IGNORED,VK_QUEUE_FAMILY_IGNORED,src.image,one};
        vkCmdPipelineBarrier(cb,VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,VK_PIPELINE_STAGE_TRANSFER_BIT,0,0,nullptr,0,nullptr,1,&b);
        VkClearColorValue pixels{{float(!frame),float(frame),0,1}};
        if (ground) pixels={{0,0,1,1}};
        if (animated) {
            VkBufferImageCopy upload{3072,0,0,{VK_IMAGE_ASPECT_COLOR_BIT,0,0,1},{},{2,2,1}};
            vkCmdCopyBufferToImage(cb,buffer,src.image,b.newLayout,1,&upload);
        } else vkCmdClearColorImage(cb,src.image,b.newLayout,&pixels,1,&one);
        b.oldLayout=b.newLayout; b.newLayout=VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        b.srcAccessMask=VK_ACCESS_TRANSFER_WRITE_BIT; b.dstAccessMask=VK_ACCESS_SHADER_READ_BIT;
        vkCmdPipelineBarrier(cb,VK_PIPELINE_STAGE_TRANSFER_BIT,VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,0,0,nullptr,0,nullptr,1,&b);
        VkClearValue bg{};
        bg.color.float32[2]=bg.color.float32[3]=1;
        if (depth) bg.depthStencil={frame ? .75f : .25f,0};
        if (sampled) {
            b.image=scene.image;
            b.srcAccessMask=0; b.dstAccessMask=VK_ACCESS_TRANSFER_WRITE_BIT;
            b.oldLayout=VK_IMAGE_LAYOUT_UNDEFINED; b.newLayout=VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            vkCmdPipelineBarrier(cb,VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,VK_PIPELINE_STAGE_TRANSFER_BIT,0,0,nullptr,0,nullptr,1,&b);
            VkClearColorValue z{{frame ? .75f : .25f,0,0,0}};
            vkCmdClearColorImage(cb,scene.image,b.newLayout,&z,1,&one);
            b.oldLayout=b.newLayout; b.newLayout=VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            b.srcAccessMask=VK_ACCESS_TRANSFER_WRITE_BIT; b.dstAccessMask=VK_ACCESS_SHADER_READ_BIT;
            vkCmdPipelineBarrier(cb,VK_PIPELINE_STAGE_TRANSFER_BIT,VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,0,0,nullptr,0,nullptr,1,&b);
        }
        VkRenderPassBeginInfo pass_info{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,nullptr,pass,fb,rect,1,&bg};
        vkCmdBeginRenderPass(cb,&pass_info,VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(cb,VK_PIPELINE_BIND_POINT_GRAPHICS,pipeline);
        vkCmdBindDescriptorSets(cb,VK_PIPELINE_BIND_POINT_GRAPHICS,pl,0,1,&set,0,nullptr);
        const VkDeviceSize offset=0;
        vkCmdBindVertexBuffers(cb,0,1,&buffer,&offset);
        vkCmdDraw(cb,3,1,0,0);
        vkCmdEndRenderPass(cb);
        VkBufferImageCopy copy{256,0,0,{VK_IMAGE_ASPECT_COLOR_BIT,0,0,1},{},{side,side,1}};
        if (depth) copy.imageSubresource.aspectMask=VK_IMAGE_ASPECT_DEPTH_BIT;
        vkCmdCopyImageToBuffer(cb,dst.image,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,buffer,1,&copy);
        OK(vkEndCommandBuffer(cb));
        VkSubmitInfo submit{VK_STRUCTURE_TYPE_SUBMIT_INFO,nullptr,0,nullptr,nullptr,1,&cb};
        OK(vkQueueSubmit(queue,1,&submit,VK_NULL_HANDLE));
        OK(vkQueueWaitIdle(queue)); // test harness only
        for (unsigned n=0;n<side*side;++n) {
            auto* rgba=static_cast<const uint16_t*>(data)+128+n*4;
            if (depth) {
                REQUIRE(static_cast<const float*>(data)[64+n]==(frame ? .75f : .5f));
            } else if (motion) {
                auto* delta=static_cast<const int16_t*>(data)+128+n*2;
                REQUIRE(delta[0]==(frame ? 0 : 4096) && delta[1]==0);
            } else if (sampled && frame) {
                REQUIRE(!rgba[0] && !rgba[1] && rgba[2]==0x3c00 && rgba[3]==0x3c00);
            } else if (ground) {
                REQUIRE(!rgba[0] && !rgba[1] && rgba[2]==0x3d00 && rgba[3]==0x3c00);
            } else if (animated) {
                REQUIRE(rgba[1-frame]==0x3800 && rgba[frame]==0 && rgba[2]==0x3800 && rgba[3]==0x3c00);
            } else if (program) {
                REQUIRE(rgba[0]==(frame ? 0x3400 : 0) && !rgba[1] &&
                        rgba[2]==(frame ? 0x3800 : 0x3c00) && rgba[3]==0x3c00);
            } else {
                REQUIRE(rgba[frame] == 0x3800 && rgba[1-frame] == 0 && rgba[2] == 0x3800 && rgba[3] == 0x3c00);
            }
        }
    }
    OK(vkResetCommandBuffer(cb,0));
    vkDestroyPipeline(d,pipeline,nullptr);
    for (auto s : shaders) vkDestroyShaderModule(d,s.module,nullptr);
    vkDestroyFramebuffer(d,fb,nullptr);
    vkDestroyRenderPass(d,pass,nullptr);
    vkDestroyPipelineLayout(d,pl,nullptr);
    OK(vkFreeDescriptorSets(d,pool,1,&set));
    if (sampled) vkDestroyDescriptorSetLayout(d,layout,nullptr);
    vkUnmapMemory(d,mem);
    vkDestroyBuffer(d,buffer,nullptr);
    vkFreeMemory(d,mem,nullptr);
    for (auto p : {src,dst,scene}) {
        if (!p.image) continue;
        vkDestroyImageView(d,p.view,nullptr);
        vkDestroyImage(d,p.image,nullptr);
        vkFreeMemory(d,p.ram,nullptr);
    }
    std::printf("mesh_gpu: mode %u material %u, 512 pixel checks passed\n",unsigned(mode),variant);
    if (mode==Pass::colour && !variant) {
        for (auto next : {Pass::test,Pass::write,Pass::motion}) draw(d,queue,cb,pool,layout,allocate,next);
        draw(d,queue,cb,pool,layout,allocate,Pass::test,1);
        draw(d,queue,cb,pool,layout,allocate,Pass::test,2);
        draw(d,queue,cb,pool,layout,allocate,Pass::colour,2);
        draw(d,queue,cb,pool,layout,allocate,Pass::colour,3);
    }
}
} // namespace mesh_test

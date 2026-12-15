// SPDX-License-Identifier: MIT
#if !DEFAULT_REPLY
namespace Kiln.Contracts;

public sealed partial class ProviderDouble
{
    partial void Configure()
    {
        Reply_Api_Quote = request =>
        {
            var world = Context.Libraries.World;
            var result = Source_Api_Discount.Apply(world, request.currency, 50L);
            if (!result.Succeeded) return LibraryAnswer<long>.Reject();
            Source_Api_Quoted.Publish(world, result.Value);
            return LibraryAnswer<long>.Accept(result.Value);
        };
    }
}
#endif

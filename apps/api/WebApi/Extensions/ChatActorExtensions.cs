using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Enums;

namespace BusinessOS.WebApi.Extensions;

public static class ChatActorExtensions
{
    public static ChatActor ToChatActor(this ICurrentUserContext user) =>
        new(user.CompanyId!, user.UserId!, user.Role ?? Role.ReadOnly);
}

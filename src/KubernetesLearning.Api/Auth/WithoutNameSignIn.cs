using KubernetesLearning.Api.Controllers;
using Microsoft.AspNetCore.Mvc.ApplicationModels;

namespace KubernetesLearning.Api.Auth;

internal sealed class WithoutNameSignIn : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        var auth = application.Controllers.Single(controller => controller.ControllerType == typeof(AuthController));
        auth.Actions.Remove(auth.Actions.Single(action => action.ActionMethod.Name == nameof(AuthController.Login)));
    }
}

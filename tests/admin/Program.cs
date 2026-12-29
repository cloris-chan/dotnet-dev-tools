using System.Security.Principal;

using var identity = WindowsIdentity.GetCurrent();
bool elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
int answer = elevated ? 42 : 0;
Console.WriteLine(answer); // @admin
return answer == 42 ? 0 : 1;

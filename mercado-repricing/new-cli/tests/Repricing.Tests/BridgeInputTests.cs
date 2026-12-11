using System.Diagnostics;
using System.Reflection;
using Repricing.Execution;
namespace Repricing.Tests;
public class BridgeInputTests
{
 [Fact] public async Task LargePageScriptsUseStandardInputWithoutCommandLineLimits()
 {
  var payload=new string('x',80000);
  var start=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
  start.ArgumentList.Add("-NoProfile");start.ArgumentList.Add("-Command");start.ArgumentList.Add("[Console]::Write([Console]::In.ReadToEnd().Length)");
  var method=typeof(NativeZiniao).GetMethod("Run",BindingFlags.NonPublic|BindingFlags.Static)!;
  var task=(Task<string>)method.Invoke(null,[start,TimeSpan.FromSeconds(15),CancellationToken.None,payload,false,false])!;
  Assert.Equal("80000",await task);
 }
 [Fact] public async Task ClosingStoreMayReportSuccessOnStandardError()
 {
  var start=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true};
  start.ArgumentList.Add("-NoProfile");start.ArgumentList.Add("-Command");start.ArgumentList.Add("[Console]::Error.Write('store closed'); exit 0");
  var method=typeof(NativeZiniao).GetMethod("Run",BindingFlags.NonPublic|BindingFlags.Static)!;
  Assert.Equal("",await (Task<string>)method.Invoke(null,[start,TimeSpan.FromSeconds(15),CancellationToken.None,null,true,true])!);
 }}

// Runtime helpers for the consumer installer. Missing dependencies never cause
// an automatic download or an installation of shared system components.

function NianWebViewVersionIsValid(Value: String): Boolean;
var I, Segments, Number: Integer; Part: String; AnyNonzero: Boolean;
begin
  Result := False;
  if (Length(Value) = 0) or (Length(Value) > 48) then exit;
  Segments := 0;
  Part := '';
  AnyNonzero := False;
  Value := Value + '.';
  for I := 1 to Length(Value) do begin
    if Value[I] = '.' then begin
      if Part = '' then exit;
      Number := StrToIntDef(Part, -1);
      if Number < 0 then exit;
      if Number > 0 then AnyNonzero := True;
      Inc(Segments);
      Part := '';
    end else begin
      if (Value[I] < '0') or (Value[I] > '9') then exit;
      Part := Part + Value[I];
    end;
  end;
  Result := (Segments = 4) and AnyNonzero;
end;

// Microsoft's minimum version for loading WebView2. Product APIs may require more.
function NianWebViewRuntimeCanLoad(Value: String): Boolean;
var I, P: Integer; Part: String; Parts: array of Integer;
begin
  Result := False;
  if not NianWebViewVersionIsValid(Value) then exit;
  SetArrayLength(Parts, 4);
  for I := 0 to 3 do begin
    P := Pos('.', Value);
    if P = 0 then begin Part := Value; Value := ''; end
    else begin Part := Copy(Value, 1, P - 1); Delete(Value, 1, P); end;
    Parts[I] := StrToIntDef(Part, -1);
    if Parts[I] < 0 then exit;
  end;
  Result := (Parts[0] > 86) or ((Parts[0] = 86) and
    ((Parts[1] > 0) or ((Parts[1] = 0) and (Parts[2] >= 616))));
end;

function NianDependencyHelpUrl(Kind: String): String;
begin
  if Kind = 'webview2' then
    Result := 'https://developer.microsoft.com/microsoft-edge/webview2/'
  else if Kind = 'vcruntime' then
    Result := 'https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/'
  else Result := '';
end;

function NianMissingRuntimeName(WebViewPresent, VcRegistryPresent: Boolean; VcInstalled: Cardinal): String;
begin
  if not WebViewPresent then Result := 'webview2'
  else if not VcRegistryPresent or (VcInstalled <> 1) then Result := 'vcruntime'
  else Result := '';
end;

function NianWebViewRegistered(RootKey: Integer): Boolean;
var Version: String;
begin
  Result := RegQueryStringValue(RootKey,
    'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
    'pv', Version) and NianWebViewRuntimeCanLoad(Version);
end;

procedure NianPromptMissingRuntime(Kind, DisplayName: String);
var Url: String; ErrorCode: Integer;
begin
  Url := NianDependencyHelpUrl(Kind);
  if Url = '' then exit;
  Log('Required runtime not detected: ' + Kind);
  if WizardSilent then exit;
  if SuppressibleMsgBox('未检测到 ' + DisplayName + '。安装后请重新运行年年互联安装程序。' + #13#10#13#10 +
      '是否打开微软官方页面？', mbConfirmation, MB_YESNO, IDNO) = IDYES then
    if not ShellExec('open', Url, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode) then
      SuppressibleMsgBox('无法打开浏览器。请访问：' + #13#10 + Url, mbInformation, MB_OK, IDOK);
end;

function NianWindowsRuntimesPresent: Boolean;
var Installed: Cardinal; WebViewPresent, VcRegistryPresent: Boolean; Missing: String;
begin
  WebViewPresent := NianWebViewRegistered(HKLM32) or NianWebViewRegistered(HKCU32) or NianWebViewRegistered(HKCU64);
  Installed := 0;
  VcRegistryPresent := False;
  if WebViewPresent then begin
    // Presence alone is not a validated minimum version for this build.
    VcRegistryPresent := RegQueryDWordValue(HKLM64,
      'Software\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', Installed);
  end;
  Missing := NianMissingRuntimeName(WebViewPresent, VcRegistryPresent, Installed);
  Result := Missing = '';
  if Missing = 'webview2' then NianPromptMissingRuntime(Missing, 'Microsoft Edge WebView2 Runtime')
  else if Missing = 'vcruntime' then NianPromptMissingRuntime(Missing, 'Microsoft Visual C++ x64 运行库');
end;

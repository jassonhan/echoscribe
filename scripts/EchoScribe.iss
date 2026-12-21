; EchoScribe 安装包脚本 (Inno Setup 6)
; 免管理员、单文件、装完即用：内置 .NET 运行时 + whisper.cpp 原生库 + Whisper 模型
;                              + SenseVoice 中文 ASR + Spleeter 人声分离 + 3D-Speaker 声纹
;                              + sherpa-onnx / ONNX Runtime
;
; 1.1.1 修复：升级安装时若旧实例仍在运行，被加载的 DLL/EXE 无法删除，
;             会报 "DeleteFile failed; code 5 拒绝访问"。
;             处理顺序：① 发命名事件请旧实例自行退出（不结束进程）
;                       ② CloseApplications 用 Restart Manager 兜底关闭旧版
;                       ③ restartreplace 作为最后兜底，绝不弹 code 5
;



; 1.3.21：已显示的正确答案不再被删 —— 稳定前缀保护（LocalAgreement：连续两轮一致的前缀锁定，
;        后续轮次改写/塌缩不再覆盖已确认文本）；预览去重重叠门槛 3→4 字且英文要求词边界。
; 1.3.20：精修可见可控 —— 进度「精修中 i/N」、详情栏实时显示已完成句数、新增「停止精修」按钮（托盘/热键再点一次也可停）。
; 1.3.19：吞字/半句改善（内容驱动断句：攒到整段、按完整句切，可在设置页关闭）；停止后 CPU 占用修复
;        （波形计时器静止停转、停止/精修期间不再重绘草稿、超长会话跳过停止后精修）。
; 1.3.18：聆听中切换模型/设备卡在「处理中」修复：重启链路按代次收尾 + 引擎实例统一会话锁 +
;        UI 侧重启流程可超时恢复；SenseVoice 改为按时间戳句界切提交（不再把句子拦腰切开）。
;
; 1.3.11：转写草稿「点英文词查释义」（WordCore 开放 API）+ 定稿稳定性修复
;        （模糊句匹配：改一两个字不再重置稳定计时；预览与已定稿尾巴去重；提交后立即刷新预览）。
;        发布源改为固定的 build\publish —— 1.3.10/1.3.11 曾误打包 build\publish-1.3.9 快照，
;        导致安装出来仍是 1.3.9；build.ps1 现已加断言（产物版本必须等于项目版本）。
;
; 1.3.10：查词功能（转写草稿点击英文单词，调 WordCore /api/v1/unit）。
;
; 1.3.9：内存回收 —— 停止后立即释放 ASR 引擎与 UVR 分离器（旧实现只在下次开始才 Dispose，
;        于是「已停止」仍常驻 3~7 GB）；UVR 单次输入封顶 8 s 且每块换新会话，
;        20 s 音频峰值 8594.6 MB → 3288.1 MB；新增 --mem-probe 与长段切块回归断言。
;        发布源改为 build\publish-1.3.9。
; 1.3.8：ONNX 后端不再写死 CPU —— 新增「智能分配」（人声分离/声纹走 CUDA、识别留 CPU），
;        实测 8 秒音频分离 CPU 时间 27984 → 1500 ms；GPU 运行库为可选加速包，主包不含大 DLL；
;        设置页新增 ONNX 加速后端下拉与三颗设备的可用性说明；发布源改为 build\publish-1.3.8。
; 1.3.7：Whisper 换 Vulkan 后端（实测 4.7×，包体 +58 MB）、收尾时按钮出「处理中」不再弹框、
;        「实时预览」升级为可编辑的「转写草稿」（停止不清空）、新增「隐藏详情」开关；
;        发布源改为 build\publish-1.3.7。
;
; 1.3.6：换人即断句（阈值 0.42→0.32，误判由「持续两窗口 + 档案 id 必须不同」兜住）、
;        预览升级为完整流式稿（展开/复制/导出 TXT）、人声分离开关运行中立即生效、
;        说话人样本改用设备原生采样率（48 kHz）落盘（修「历史语音糊、BGM 像被清掉」）；
;        发布源改为 build\publish-1.3.6。
;
; 1.3.5：定稿判定重做（句号后还有字 + 稳定 1 秒才断句）、实时预览改为独立面板且不再清空、
;        人声分离增量缓存（歌曲模式 RTF 5.3 → 0.59）、无标点引擎按停顿断句；
;        发布源改为 build\publish-1.3.5。
;
; 1.3.4：识别语言热切换（下拉框改完立即重载解码器，不必停止再开始）、
;        半角句点 '.' 计入句末（修「英文一直 0 段」）、正式解码节流 + 软上限整段落盘兜底；
;        发布源改为 build\publish-1.3.4。
;
; 1.3.3：语义断句（按标点/换人提交，替掉能量低谷硬切）、一条记录=一句、
;        连续缓冲 + 静音锚点提交；发布源改为 build\publish-1.3.3。
;
; 1.3.2：引擎与模型合并为一个下拉（首页可选 SenseVoice / Paraformer / 未下载档位）、
;        UVR MDX-Net 人声分离（替代 Spleeter，伴奏残留与高频失真明显更少）、
;        歌曲模式默认不做说话人分离（修一首歌 15 个发言人）、人物页可一键合并相似人物、
;        百炼模型名拼写自动纠正；发布源改为 build\publish-1.3.2。
;
; 1.3.1：识别中实时预览、人物页崩溃与幽灵人物修复、标题栏版本号、
;        主界面歌曲模式入口、运行设备/线程选择；发布源改为 build\publish-1.3.1。
;
; 1.3.0：新增 SenseVoice 中文 ASR / Spleeter 人声分离（歌曲模式）、9 个本地模型、
;        7 家云服务商 + 按服务商动态凭据字段；新增 --provider-test / --engine-test；
;        发布源改为 build\publish-1.3.0-final（旧目录被一个运行中的 GUI 实例锁住，
;        按「不结束用户进程」约束另开隔离目录），随包内置 models\sensevoice 与
;        models\spleeter。
;
; 1.2.1：修复「开始后提示词不变」、音乐段吐字幕幻觉、识别反应缓慢；
;        新增 --file-test / --speaker-file-test 两个真实歌曲回归；发布源改为 build\publish-1.2.1。
;
; 1.2.0：新增说话人分离 / 人物管理；发布源改为 build\publish-1.2.0。
;        默认退出事件名必须是正式名字，否则老版本收不到升级退出请求。
;        需要「不惊动用户正在运行的实例」做静默安装验证时，用 /D 覆盖这两个宏：
;          ISCC.exe /DSetupSuffix=-verify
;                   /DExitEventName=EchoScribe_VerifyExit_2026_v1 EchoScribe.iss
;        生成的验证包装到隔离 /DIR= 即可跑完整的安装 / 自检 / 卸载回归。

#ifndef SetupSuffix
  #define SetupSuffix ""
#endif
#ifndef ExitEventName
  #define ExitEventName "EchoScribe_ExitRequest_v1"
#endif
; 出厂目录：默认 build\publish；build.ps1 在该目录被运行中的程序锁住时会用 /D 覆盖成
; build\publish-<版本>，断言保证两者都不是旧快照。
#ifndef PublishSrc
  #define PublishSrc "..\build\publish"
#endif

; 版本号只在这里出现一次：AppVersion / AppVerName / 文件名 / 安装包文件版本都引用它。
; build.ps1 会断言这里的值等于 csproj 的 <Version>，防止「包名是新版、内容/元数据是旧版」。
#ifndef AppVer
  #define AppVer "1.3.21"
#endif

[Setup]
AppId={{B7E31A52-9C64-4E18-A0D3-6F2B8C41D905}
AppName=回声听写
AppVersion={#AppVer}
AppVerName=回声听写 EchoScribe {#AppVer}
AppPublisher=EchoScribe
AppPublisherURL=https://github.com/
AppComments=系统音频与麦克风实时语音转文字，自动区分说话人，完全离线免费
DefaultDirName={localappdata}\Programs\EchoScribe
DefaultGroupName=回声听写
DisableProgramGroupPage=yes
DisableDirPage=yes
OutputDir=..\build\installer
OutputBaseFilename=EchoScribe-Setup-{#AppVer}{#SetupSuffix}
SetupIconFile=..\assets\icon.ico
UninstallDisplayIcon={app}\EchoScribe.exe
UninstallDisplayName=回声听写 EchoScribe
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
VersionInfoVersion={#AppVer}.0
VersionInfoCompany=EchoScribe
VersionInfoDescription=回声听写安装包
ShowLanguageDialog=no
; 升级时自动关闭占用 {app} 内文件的旧实例（Restart Manager），免管理员亦可
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "default"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
default.CreateDesktopIconChs=创建桌面快捷方式
default.AdditionalIconsChs=附加图标
default.LaunchEchoScribe=立即启动 回声听写

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIconChs}"; GroupDescription: "{cm:AdditionalIconsChs}"; Flags: unchecked

[Files]
; VC++ 2022 运行库：仅当系统缺失时才释放并静默安装
Source: "..\tools\vc_redist.x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsVcRedist
; 主程序（含 self-contained .NET 运行时、NAudio、whisper.dll、ASR 模型、
; 3D-Speaker 中文声纹模型、sherpa-onnx / onnxruntime 原生库）
; restartreplace：万一文件仍被占用，登记为重启后替换而不是报错中止
; Excludes：回归测试报告与调试符号不随安装包分发
Source: "{#PublishSrc}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs restartreplace; Excludes: "*-test.txt,selftest.txt,ui-audit.txt,gui-smoke.txt,ui-shot*,make-test-audio.txt,*.pdb,*.log"

[Icons]
Name: "{group}\回声听写"; Filename: "{app}\EchoScribe.exe"; IconFilename: "{app}\icon.ico"
Name: "{group}\卸载 回声听写"; Filename: "{uninstallexe}"
Name: "{autodesktop}\回声听写"; Filename: "{app}\EchoScribe.exe"; IconFilename: "{app}\icon.ico"; Tasks: desktopicon

[Run]
Filename: "{tmp}\vc_redist.x64.exe"; Parameters: "/install /quiet /norestart"; Flags: waituntilterminated runhidden; Check: NeedsVcRedist; StatusMsg: "正在安装 VC++ 运行库..."
Filename: "{app}\EchoScribe.exe"; Description: "{cm:LaunchEchoScribe}"; Flags: nowait postinstall skipifsilent

[Code]
const
  EVENT_MODIFY_STATE = $0002;
  SYNCHRONIZE        = $00100000;
  EXIT_EVENT         = '{#ExitEventName}';
  APP_MUTEX          = 'EchoScribe_SingleInstance_2026_v1';

function OpenEventW(dwDesiredAccess: DWORD; bInheritHandle: Integer; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function OpenMutexW(dwDesiredAccess: DWORD; bInheritHandle: Integer; lpName: string): THandle;
  external 'OpenMutexW@kernel32.dll stdcall';
function ResetEvent(hEvent: THandle): Integer;
  external 'ResetEvent@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): Integer;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Integer;
  external 'CloseHandle@kernel32.dll stdcall';
procedure WinSleep(dwMilliseconds: DWORD);
  external 'Sleep@kernel32.dll stdcall';

function NeedsVcRedist: Boolean;
begin
  Result := not FileExists(ExpandConstant('{sys}\msvcp140.dll'));
end;

function AppStillRunning: Boolean;
var
  m: THandle;
begin
  m := OpenMutexW(SYNCHRONIZE, 0, APP_MUTEX);
  Result := (m <> 0);
  if m <> 0 then CloseHandle(m);
end;

{ 优先请旧实例「自己退出」：它收到命名事件后会保存设置并调用 Shutdown，
  全程不调用任何按进程名结束进程的操作。旧版本没有此监听时 OpenEvent 返回 0，
  由 CloseApplications (Restart Manager) 兜底。 }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  h: THandle;
  i: Integer;
begin
  Result := '';
  h := OpenEventW(EVENT_MODIFY_STATE, 0, EXIT_EVENT);
  if h <> 0 then
  begin
    ResetEvent(h);
    SetEvent(h);
    CloseHandle(h);
    for i := 1 to 20 do
    begin
      if not AppStillRunning then Break;
      WinSleep(250);
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if not FileExists(ExpandConstant('{app}\EchoScribe.exe')) then
      MsgBox('安装似乎未正确完成：未找到 EchoScribe.exe。', mbError, MB_OK);
  end;
end;

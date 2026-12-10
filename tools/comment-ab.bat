@echo off
rem ===========================================================================
rem  BiliDesk 实机 A/B 启动器（评论滚动发虚 / 崩溃排查，2026-12-11）
rem
rem  用法：双击运行（交互菜单），或在 cmd 里带参数：
rem     comment-ab.bat 1                 A/B 模式 1~7（见菜单）
rem     comment-ab.bat 2 "D:\x\BiliDesk.exe"   第 2 个参数可指定 exe 路径
rem     comment-ab.bat plain             不带任何调试开关启动
rem     comment-ab.bat logs              打开日志目录
rem
rem  ★ 环境变量是给**新进程**的：BiliDesk 是单实例，已有一个在跑（含托盘）时
rem    再启动只会把旧窗口叫到前台，开关不会生效。脚本会先问要不要结束它。
rem ===========================================================================
setlocal EnableExtensions
chcp 65001 >nul

rem ---- 找到 exe ----------------------------------------------------------
set "APP="
if not "%~2"=="" set "APP=%~2"
if defined APP goto have_app
if defined BILIDESK_EXE set "APP=%BILIDESK_EXE%"
if defined APP goto have_app
set "APP=%ProgramFiles%\BiliDesk\BiliDesk.exe"
if exist "%APP%" goto have_app
set "APP=%LocalAppData%\Programs\BiliDesk\BiliDesk.exe"
:have_app

rem ---- 模式 -------------------------------------------------------------
set "MODE=%~1"
if "%MODE%"=="" goto menu

:dispatch
if /I "%MODE%"=="plain" goto m_plain
if /I "%MODE%"=="0" goto m_plain
if /I "%MODE%"=="1" goto m_1
if /I "%MODE%"=="2" goto m_2
if /I "%MODE%"=="3" goto m_3
if /I "%MODE%"=="4" goto m_4
if /I "%MODE%"=="5" goto m_5
if /I "%MODE%"=="6" goto m_6
if /I "%MODE%"=="7" goto m_7
if /I "%MODE%"=="8" goto m_8
if /I "%MODE%"=="9" goto m_9
if /I "%MODE%"=="10" goto m_10
if /I "%MODE%"=="11" goto m_11
if /I "%MODE%"=="logs" goto logs
echo 未知模式：%MODE%
goto menu

rem ---- 先清掉全部相关开关，避免模式之间互相污染 --------------------------
:clear
set "BILIDESK_COMMENT_DEBUG="
set "BILIDESK_NO_COMMENT_RELEASE="
set "BILIDESK_COMMENT_RELEASE_SCROLLING="
set "BILIDESK_TEXT_DISPLAY="
set "BILIDESK_EMOJI_MODE="
set "BILIDESK_NO_EMOTE_IMAGES="
set "BILIDESK_COMMENT_DUMP="

set "BILIDESK_FORCE_SOFTWARE_RENDER="
set "BILIDESK_SCROLL_PROBE="
set "BILIDESK_MPV_DEBUG="
set "NOTE="
goto :eof

:m_plain
call :clear
set "NOTE=基线：不带任何开关"
goto launch

:m_1
call :clear
set "BILIDESK_COMMENT_DEBUG=1"
set "NOTE=1 基线+仪器：滚动中应几乎无 [CommentRelease]，停手约 0.6s 后出现一批"
goto launch

:m_2
call :clear
set "BILIDESK_COMMENT_DEBUG=1"
set "BILIDESK_NO_COMMENT_RELEASE=1"
set "NOTE=2 完全关闭评论离屏释放（判决释放链）：崩塌=这条链，同时看内存是否飙高"
goto launch

:m_3
call :clear
set "BILIDESK_COMMENT_DEBUG=1"
set "BILIDESK_COMMENT_RELEASE_SCROLLING=1"
set "NOTE=3 视为一直空闲（约旧行为）：滚动中也按满额释放，用来对比崩溃频率与停手卡顿"
goto launch

:m_4
call :clear
set "BILIDESK_TEXT_DISPLAY=1"
set "NOTE=4 评论正文 TextFormattingMode=Display：与默认对比滚动中的发虚"
goto launch

:m_5
call :clear
set "BILIDESK_FORCE_SOFTWARE_RENDER=1"
set "NOTE=5 软件渲染：发虚消失则说明是 GPU 合成/运动期重采样，不是排版 churn"
goto launch

:m_6
call :clear
set "BILIDESK_SCROLL_PROBE=1"
set "NOTE=6 滚动帧率探针：看停手后那一拍是否有一帧超长"
goto launch

:m_7
call :clear
set "BILIDESK_MPV_DEBUG=1"
set "NOTE=7 播放器侧全量 mpv 日志（会让 player-debug.txt 很快变大，只在排查播放问题时用）"
goto launch

rem ---- 2026-12-11 第二批：emoji / 内容特征 ----
:m_8
call :clear
set "BILIDESK_EMOJI_MODE=strip"
set "NOTE=8 emoji 去修饰符(UFEOF/ZWJ/肤色)后整段一个 Run：验 WPF 字体回退是否崩溃源"
goto launch

:m_9
call :clear
set "BILIDESK_EMOJI_MODE=joined"
set "NOTE=9 emoji 不切分(整段一个 Run)：验“按 cluster 切分+指定 Symbol 字体”是否是崩溃源"
goto launch

:m_10
call :clear
set "BILIDESK_NO_EMOTE_IMAGES=1"
set "NOTE=10 B 站表情当纯文字(不插 InlineUIContainer 图片)：验内联异步图片是否是崩溃源"
goto launch

:m_11
call :clear
set "BILIDESK_COMMENT_DUMP=1"
set "NOTE=11 把每条评论的内容特征(长度/表情数/@数/vs16/ZWJ)写进 player-debug"
goto launch

rem ---- 启动 -------------------------------------------------------------
:launch
if not exist "%APP%" (
    echo.
    echo [X] 找不到 BiliDesk.exe
    echo     默认找的是："%ProgramFiles%\BiliDesk\BiliDesk.exe"
    echo     可把路径作为第 2 个参数传进来：comment-ab.bat %MODE% "D:\...\BiliDesk.exe"
    echo     或先设 BILIDESK_EXE 环境变量。
    goto end
)

echo.
echo ==========================================================
echo  %NOTE%
echo  exe : %APP%
echo  视频: https://www.bilibili.com/video/BV1uxCLzXE8p/
echo  手势: 拖滚动条快速滚约 30 屏 -^> 停手 3 秒
echo  记录: 是否崩 / 崩在停手后多久 / 滚动中是否发虚 / 停手后多久变清楚
echo ==========================================================
echo.

rem 单实例：已有进程在跑时开关不会生效
tasklist /FI "IMAGENAME eq BiliDesk.exe" 2>nul | find /I "BiliDesk.exe" >nul
if errorlevel 1 goto launch_now

echo [i] 检测到 BiliDesk 已经在运行（可能在托盘里）。
echo     环境变量只对**新进程**生效，必须先退出它。
choice /C YN /M "现在结束它并继续"
if errorlevel 2 goto end
taskkill /IM BiliDesk.exe >nul 2>&1
timeout /t 2 /nobreak >nul
tasklist /FI "IMAGENAME eq BiliDesk.exe" 2>nul | find /I "BiliDesk.exe" >nul
if errorlevel 1 goto launch_now
echo [i] 还在运行，强制结束
taskkill /F /IM BiliDesk.exe >nul 2>&1
timeout /t 1 /nobreak >nul

:launch_now
start "" /D "%~dp0" "%APP%"
echo.
echo 已启动。日志位置：
echo   %LocalAppData%\BiliDesk\errors.txt
echo   %TEMP%\player-debug.txt
echo.
echo 崩溃或复现后：请把上面两个文件（尤其是崩溃前最后 1 秒的 player-debug.txt）
echo 和「设置 - 关于 - 导出诊断」生成的报告一起发回。
echo.
goto end

rem ---- 打开日志目录 -----------------------------------------------------
:logs
if not exist "%LocalAppData%\BiliDesk" goto logs_temp
start "" "%LocalAppData%\BiliDesk"
:logs_temp
start "" "%TEMP%"
goto end

rem ---- 菜单 -------------------------------------------------------------
:menu
echo.
echo  BiliDesk 实机 A/B 启动器（评论滚动发虚 / 崩溃排查）
echo ------------------------------------------------------------
echo   1  基线+仪器         COMMENT_DEBUG=1
echo   2  关闭离屏释放       + NO_COMMENT_RELEASE=1
echo   3  约旧行为（一直空闲）+ COMMENT_RELEASE_SCROLLING=1
echo   4  正文 Display 模式   TEXT_DISPLAY=1
echo   5  软件渲染           FORCE_SOFTWARE_RENDER=1
echo   6  滚动帧率探针       SCROLL_PROBE=1
echo   7  mpv 全量日志        MPV_DEBUG=1
echo   8  emoji 去修饰符       EMOJI_MODE=strip
echo   9  emoji 不切分         EMOJI_MODE=joined
echo  10  表情当纯文字         NO_EMOTE_IMAGES=1
echo  11  评论内容特征日志     COMMENT_DUMP=1
echo   0  不带开关启动
echo   L  打开日志目录
echo   Q  退出
echo ------------------------------------------------------------
set "MODE="
set /p "MODE=选择: "
if not defined MODE goto end
if /I "%MODE%"=="l" goto logs
if /I "%MODE%"=="q" goto end
goto dispatch

:end
endlocal

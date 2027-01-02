# 任务管理系统架构文档

## 目录
1. [系统概述](#系统概述)
2. [核心组件](#核心组件)
3. [接口体系](#接口体系)
4. [父子任务机制](#父子任务机制)
5. [进度报告系统](#进度报告系统)
6. [Hangfire集成](#hangfire集成)
7. [任务配置](#任务配置)
8. [数据模型](#数据模型)
9. [开发指南](#开发指南)
10. [最佳实践](#最佳实践)

## 系统概述

### 架构目标

NineKgTools的任务管理系统是一个**统一的后台任务调度引擎**，负责协调所有异步任务的执行、监控和管理。

**核心设计目标**：
- 单项和批次共享 `ITask` 描述，分别声明执行和派发能力。
- **灵活调度**：支持即时任务、定时任务、父子任务
- **实时反馈**：提供进度报告和观察者模式通知
- **可扩展性**：易于添加新的任务类型

### 核心特性

- ✅ **5级优先级队列**：Critical、High、Normal、Low、Background
- ✅ **父子任务支持**：实现复杂的批量处理场景
- ✅ **实时进度追踪**：观察者模式，前端可订阅进度更新
- ✅ 两个宿主分别使用 Hangfire 内存队列，重启后重新扫描监控目录
- ✅ **元数据存储**：任务对象和Hangfire Job解耦管理
- ✅ **配置驱动**：定时任务通过YAML配置文件管理

### 整体架构

```mermaid
graph TB
    A[应用层 Pages/API] -->|提交任务| B[UnifiedTaskService]
    B -->|存储元数据| C[TaskMetadataStore]
    B -->|报告进度| D[TaskProgressService]
    B -->|按键查找| E[ScheduledTaskCatalog]
    B -->|调度执行| F[Hangfire]

    F -->|单项识别及重试| W[identification 专用队列]
    F -->|批次与其他任务| G[普通工作线程]
    G -->|Critical| H1[关键任务]
    G -->|High| H2[高优先级]
    G -->|Normal| H3[普通任务]
    G -->|Low| H4[低优先级]
    G -->|Background| H5[后台任务]

    F -->|调度| I[ITask]
    I -->|立即或入队执行| J1[IExecutableTask]
    I -->|批量派发| J2[IParentTask]
    J2 -->|生成| J1

    D -->|通知| K[观察者 Observer]
    K -->|更新UI| A
```

### 技术选型

| 技术 | 用途 | 说明 |
|------|------|------|
| **Hangfire** | 任务调度框架 | MemoryStorage 保存当前进程的作业和调度状态 |
| **观察者模式** | 进度通知 | TaskProgressService 实现发布-订阅 |
| **TaskMetadataStore** | 活动任务 | 记录当前尝试、取消令牌和批次，终结后释放 |
| **IServiceScopeFactory** | 依赖注入 | 避免跨作用域的服务生命周期问题 |

## 核心组件

### 1. UnifiedTaskService（统一任务服务）

**位置**：`Core/Services/Tasks/UnifiedTaskService.cs`

任务服务负责派发、重试、取消及发布最终结果。单项入队使用 `SubmitTaskAsync`，批次使用 `SubmitParentTaskAsync`。两个方法均返回当前的 Hangfire `JobId`。用户界面使用稳定的 `ITask.TaskId` 查询进度，并通过 `CancelByIdAsync(taskId)` 取消。

### 2. TaskMetadataStore（元数据存储）

[TaskMetadataStore](../../NineKgTools.Core/Core/Services/Tasks/TaskMetadataStore.cs) 在进程内保存活动任务及作业映射。任务进入重试后保留业务 ID，替换作业 ID，并拒绝重复或过期投递。使用 `CancelTaskAsync(jobId)` 只能取消仍有关联的作业。命令行调用方可用 `WaitForCompletionAsync(taskId, timeout)` 等待业务结果发布。

任务对象独立于搜索缓存和 1,000 条执行历史。根任务设有 24 小时的超时保护。子任务丢失时，超时会撤回仍排队的作业、发出取消信号并记录失败。超时后外部操作仍有可能继续，入库时仍须校验来源状态。

### 3. TaskProgressService（进度服务）

[进度服务](../../NineKgTools.Core/Core/Services/Progress/TaskProgressService.cs) 通过 `GetProgress(taskId)` 返回单项进度，`GetTaskTree(taskId)` 和 `GetAllRootTasks()` 提供树形视图。`Subscribe` 和 `Unsubscribe` 管理观察者。任务执行器在注册时创建进度，在最后一次尝试后写入结束时间。监控注册完成后仍可上报文件事件。

### 4. ScheduledTaskCatalog（定时任务目录）

[注册入口](../../NineKgTools.Core/Core/Services/ServiceCollectionExtensions.cs)用 `AddScheduledTask<T>(key, displayName)` 同时注册实现和[目录项](../../NineKgTools.Core/Core/Services/Tasks/ScheduledTaskCatalog.cs)。`scheduled_tasks[].type` 对应注册键，查找时忽略大小写。浏览目录时只读取定义，运行时由 `UnifiedTaskService` 在独立的异步作用域中创建实例、复制参数字典、调用执行入口并释放资源。未知键在执行前报错。

## 接口体系

| 接口 | 现有职责 | 实现与调用约束 |
|---|---|---|
| [ITask](../../NineKgTools.Core/Core/Services/Tasks/Interfaces/ITask.cs) | 身份、类型、优先级和参数校验 | 每次新提交创建新实例和 `TaskId`，重试复用业务 ID |
| [IExecutableTask](../../NineKgTools.Core/Core/Services/Tasks/Interfaces/ITask.cs) | 带进度和取消令牌的 `ExecuteAsync` | [单文件识别](../../NineKgTools.Core/Core/Services/Tasks/IdentificationTasks/SingleSourceIdentificationTask.cs)、定时任务和文件夹监控使用此入口 |
| [ScheduledTaskBase](../../NineKgTools.Core/Core/Services/Tasks/Base/ScheduledTaskBase.cs) | 通用进度和参数 | 实现 `RunAsync(CancellationToken)`，按需覆盖 `ValidateParameters()` |
| [IParentTask](../../NineKgTools.Core/Core/Services/Tasks/Interfaces/IParentTask.cs) | 生成可执行的子任务，处理最终结果 | [批量识别](../../NineKgTools.Core/Core/Services/Tasks/IdentificationTasks/BatchSourceIdentificationTask.cs)经 `SubmitParentTaskAsync` 派发 |

### IParentTask（父任务）

`CreateChildTasksAsync` 接收取消令牌，返回 `List<IExecutableTask>`。整批完成后，调度器把最终结果列表交给 `OnAllChildTasksCompletedAsync`。进度、历史和取消都使用同一个业务 ID，调用方无需向批次对象再次索取结果。

## 父子任务机制

### 执行流程

```mermaid
sequenceDiagram
    participant G as 普通工作线程
    participant B as BatchState
    participant Q as 识别队列
    participant W as 识别工作线程
    G->>B: 登记全部子任务 ID
    loop 每个子任务
        G->>Q: 按业务 ID 入队
        opt 派发失败
            G->>B: 登记该项失败
        end
    end
    G->>B: 标记派发结束，释放线程
    Q->>W: 领取单项任务
    alt 允许重试
        W->>Q: 延迟入队，替换 JobId
    else 已有最终结果
        W->>B: 登记成功、失败或取消
    end
    B->>B: 派发已结束且全部 ID 均有结果，汇总一次
```

子任务可在派发结束前完成。[BatchState](../../NineKgTools.Core/Core/Services/Tasks/BatchState.cs) 在同一把锁内按子任务 ID 去重、更新计数并判断是否可以汇总。已结束的批次拒绝迟到的更新。合法空目录直接结算。目录无法枚举时记录失败。

单次尝试中的 `CompleteAsync` 和 `FailAsync` 不发布终态。执行器在保存结束、确认无需重试后统一更新进度、观察者和历史。批次统计中 `ProcessedItems` 表示成功数，`FailedItems` 表示失败数，`CancelledItems` 表示取消数。任意最终失败都会使整批失败。无失败但有取消时整批取消。用户取消整个批次后，已提交的数据保留。监控在扫描之前就已经开始，不受批次的结果影响。

## 文件监控中断与恢复

监控和扫描互不依赖。添加监视文件夹和启动程序时，先开始监控，等到已经在监听再提交扫描，这样中间放进来的文件不会漏掉。刚加进监视列表的文件夹，扫描不收的第一层文件夹也由监控等它写完之后识别，和平时放进来的一样：媒体文件可能都在下一层，或者正在往里拷。启动时接着监视的不收，那些多半是按年份、社团整理的架子。扫描没有找到作品、失败、被取消，或者存储没有答复而没能开始，都照样监视。用户移除监视文件夹时先移出列表再停止，还没有开始的监控看到它不在列表里就不再开始。

监视列表只由 [WatchFolderService](../../NineKgTools.Core/Core/Services/Files/WatchFolderService.cs) 修改，两端的页面、拖放和首次引导都用它。它先用 `ConfigStore.UpdateAsync` 写进配置文件，写好之后才开始或停止监控。写不进去时列表恢复原样，监控不动，异常交给界面说明。改动、写盘和恢复都在配置的写锁里，别处同时保存不会把没有做成的改动带进文件。

[MonitorService](../../NineKgTools.Core/Core/Services/Files/MonitorService.cs) 通过 `StartAsync` 注册目录，按规范化路径去重。锁里只登记，建立监听要访问磁盘，在锁外限时进行，断开的存储不会挡住别的目录启动、停止和程序退出。超时之后才返回的监听器马上释放。暂时读不到的目录也可以注册（`isReady: false`），例如开机时还没有接上的 NAS，恢复后再建立监听并补扫，任务从头到尾是同一个。`GetStatus` 查询单个目录，`GetStatuses` 返回所有注册项的不可变快照。未注册时返回空值。`IsRecovering` 为真时仍保留任务编号、起始时间和计数，Web 与桌面端将其显示为“正在重连并补扫”，桌面端在文件夹还读不到时写明等它恢复。读得到、建立监听时却失败的，例如系统的监听数量到了上限，同样不断重试，原因记在 `Problem` 里，两端都显示出来。

每个 [FolderMonitor](../../NineKgTools.Core/Core/Services/Files/FolderMonitor.cs) 管理一个目录。系统报告错误时立即通知恢复任务，同一次订阅的多个错误只触发一次恢复。每 5 秒检查目录是否仍可用、系统监听是否已停止、路径是否换了目标，检查[有时限](media-identification-flow.md#限时访问存储)，没有答复按不可用处理。里面没有变化时不列出来。Linux 通过 `statx` 比较设备、inode 和可用的挂载 ID，放在磁盘上的还比较创建时间：文件夹删掉之后马上新建的，常常用同一个 inode，监听已经失效，系统却不会说。网络盘、FUSE 上的创建时间可能自己会变，不比较。缺少该调用时只能检查路径可用性和监听器状态。Windows 比较卷和目录编号，不看创建时间，Samba 上往里放一个文件它就变了。macOS 的卷编号会重复使用，还要看创建时间。读不到编号时只看创建时间。

Windows 上只有 NTFS 的编号不会给别的文件夹用。在 FAT、exFAT 和 Samba 上，监视的文件夹移走之后，在原处新建的同名文件夹可能正好用到同一个编号，旧的监听却还挂在移走的那一个上：听到的不是现在这个文件夹里的变化，新放进来的又收不到。所以在这些存储上，监听期间一直开着原来的文件夹（[HeldFolder](../../NineKgTools.Core/Core/Services/Files/HeldFolder.cs)），拿它现在的编号和那个位置上现在的比，对不上就重新监听、补扫，旧的通知不再处理。那里什么都没有了的马上关掉，不然删掉了的腾不出名字来。重新监听没有成功的，也先看一眼它还在不在再决定关不关：正好移走了的话，之后在原处新建的编号可能一样，要记得它换过。停止监视时，收到了通知的改名做完了才关。移走之后又移回来的，编号一样还要里面大部分都在，才当作原来那一个。这之后编号也说明不了里面的来源登记时是不是放在这个文件夹里，它们各看自己的标识和内容，认不出来的，同名的改了名也不跟着走。Linux 和 macOS 上不这样做，一直开着的话，移动硬盘就弹不出来了。

文件夹没有换过，系统的监听也可能已经失效，或者本来就不会通知：

- Linux 上卸载之后马上又挂载，设备、inode 和挂载 ID 可能都和原来一样，监听却已经没有了。内核 6.8 起改用不会重复的挂载 ID。
- 网络盘挂载在 Linux 和 macOS 上时，系统只通知这台电脑自己做的改动，别的电脑放进去的没有通知。

所以每次检查还看文件夹的修改时间，第一层增删、改名都会让它变。变过的就把第一层列一遍，和开始监听时列出来的、之后通知过的逐个比较，连着两次都有同一个对不上，才算没有通知。不能因为收到了别的通知就算数，这台电脑和别的电脑可能同时在往里放。名字都对得上，时间却变了，又一条通知都没有的，可能是别的电脑把两部作品互换了名字，也算。网络盘上有通知也说明不了全部，同样算。列一遍很慢的，歇二十倍的时间再列。

发现了就重新监听并补扫，但是和断开之后恢复不一样：

- 一直看着，知道还是那个文件夹，不用再认。没有标识（NFS）、往里放东西创建时间就变（Samba）的，里面又换了大半时，会认成另一个。
- 只看新出现的，早就在那里的都看过了。登记过的来源照样对一遍，别的电脑可能改过名。
- 等着存储接上再进行的扫描不在这时补。扫描不等文件写完，别的电脑正拷到一半的就会识别。

补扫过之后至少歇半分钟，补扫很慢的歇得更久。有的文件系统上这个时间自己会变，连着几次名字都对得上的，歇得越来越久，最长十分钟。用户移除过、那个名字一直在的不加回来，等下次扫描才重新出现，和移除时说的一样。这期间换成了同名的另一个也一样：移除之前可能就改过标签、换过更好的版本，记着的不一定是移除时的那一个，分不清。Windows 上的 FAT 和 exFAT 不更新这个时间，用不上。

恢复时按 1、2、4、8、16、30 秒退避，之后每 30 秒重试。先建立新订阅，再把登记过的来源[对到现在的位置上](media-identification-flow.md#来源改名与移动)，然后分批查询已有来源，只有还没有结论的路径会进入稳定性检查，包括上次因为存储断开没能识别的。断开期间放进来的和平时放进来的一样处理，早就在那里的和扫描用同样的规则，没有直接放着媒体文件的文件夹不当作作品。两者靠和这个文件夹上次列出来的第一层比较来区分，最近监听过的几个文件夹都记着，中间露出过空的挂载点也不影响。有几次都对得上时，标识说明就是它的优先，其次是里面现在还在的最多的。空着的什么都对得上，排在最后，只能靠它时，以前在哪一次里看过的都不算新的。以前没有监听过的分不出来，例如启动时存储还没有接上，都算早就在那里。

监视的位置上实际是哪个文件夹（[WatchedFolder](../../NineKgTools.Core/Core/Services/Files/WatchedFolder.cs)），和一次监听（[Watch](../../NineKgTools.Core/Core/Services/Files/Watch.cs)）是分开的。第一层里看过哪些、正在等哪些写完都归文件夹。存储停顿了几秒、监听重新开始时还是同一个文件夹，正在等的接着等。补扫只看登记过没有，刚改了名、还没有按新名字识别过的来源指望不上它。

收到通知之后要等文件写完，扫描也要列一会儿，改了名的要去核对，存储可能恰好在这期间接上或者断开。所以三者都记着自己说的是哪个文件夹里的，看完磁盘再确认那里还是它。换成了别的文件夹时，还没有结论的先记在原来那个文件夹上，等它回来再看。不然挂载点里刚建的文件夹，等写完时看到的会是存储上同名的架子，早就在那里的也被当成新放进来的作品。开始监听之后、认出是哪个文件夹之前收到的通知先攒着，认出来了再按先后处理。没有监听成就断了的那一次，不知道说的是哪个文件夹里的，跟着它一起丢掉，监听成的那一次会补扫。macOS 会补发开始监听之前刚刚建好的，所以那里收到“新建”的通知时，看过了的不当成刚放进来的，和补扫一样，登记过的不再识别，移除过的等下次扫描，提交之前的那一会儿里移除的也算。扫描先收下、监视自己还没有看过的不在此列，它可能还没有写完。macOS 说一个文件自己改成了自己的，可能是从外面移进来盖住了同名的，也可能只是移进来之后又接着写，所以不当作改名。这些都看标识：和监视上次收下的、登记过的、用户移除的是同一个，就只是又通知了一遍；换成了另一个的，和刚放进来的一样处理。架子改了名还是那个架子，删掉、被别的盖掉、登记过的改名留着之后，又放进来同名的就是新的。记录是核对时才跟过去的，原来的名字上现在有的也算新的，除非收到过通知，知道是架子改成了这个名字。当作作品收下过的不算架子，只要还没有登记就再收一次：识别任务可能还在排队就改了名，也可能轮到它的时候存储正好断开。收下的记在内存里，还在排队就退出程序的，启动之后分不出来，和早就在那里的一样处理。

等文件写完由 [FileStabilityChecker](../../NineKgTools.Core/Core/Services/Files/FileStabilityChecker.cs) 负责，同一个位置同时只有一个在等。每 2 秒看一次，连着几次大小、文件数和修改时间都没有变，也没有程序开着写，才算写完。有的先占好全部的位置再往里写，只看大小看不出来。里面只有系统、NAS 自己放的文件或者忽略列表里的，还算空着。没有权限的子文件夹跳过，和识别时一样。一直等到有结果：大文件可能要拷几个小时，先建好文件夹、过一会儿才往里放的也很多，所以刚建好的空文件夹也接着等。等得越久看得越少，单个文件最长隔 10 秒，文件夹每次都要列一遍，最长隔 30 秒，列一遍就要很久的歇得更久。一直空着的可能不会再有人往里放东西，间隔不设上限，又收到同名的通知时从头算起。写完了先收下，再提交识别，这中间存储断开了、露出来的是挂载点的，不算收下，接回来之后从头再看。用户自己让它扫描的不等，按现在的样子识别。后来放进来、监视自己还没有看过的，扫描收下之后仍然由监视等它写完，再提交一次识别，不管有没有收到过它的通知，别的电脑往网络盘里放的就没有。扫描识别到的可能只有一半，它的任务也可能还没有轮到就取消了。开始监视的时候就在那里的，扫描收下时看一眼：文件自己，或者文件夹和它第一层里的哪一个，十分钟以内还变过的，多半正在往里写，也这样处理。接着往已有的文件里写，文件夹自己的修改时间不会变，所以里面的也要看。更里面的不看，一部游戏里可能有几万个文件。一个月没有放进去过东西的文件夹也不看里面，不然每次启动都要把每一首的时间看一遍，作品多、放在网络盘上时要多等几分钟。系统、NAS 自己放的不算，时间在将来的也不算，那是文件自己的时间不对，每次启动都会当成刚写过。接着写不改名字，系统不一定会通知：Windows 和 Linux 上没有，macOS 多半会再说一次新增，但是不保证。扫描的规则不收的不在此列，例如文件夹还空着，或者只有下载工具的临时文件，它和早就在那里的架子分不清，下载完之后等下次扫描。两边都识别了同一个的，已入库和等着确认的只换成写完之后的内容，没有匹配上、内容也没有变过的不再问一遍站点。存储接上了、监视还没有发现的那一会儿里扫描到的也一样，监视接上之后再等。

这期间用户移除了来源、丢弃了候选的，拷完之后不会自己又回来。移除的是不是正在拷的这一个，先看标识。标识说不清的（FAT、Samba，或者 ext4 上新文件用上了旧文件的编号），看先后：它来的时候移除的那一条已经登记了，说的就是以前叫这个名字的另一个，这一个照样识别。用户移除之后又扫描过一遍的，照常识别。又自己添加过的、只是丢弃了候选的不再识别，记下的换成写完之后的内容。

Linux 和 macOS 上看不出还有程序开着写，写的一边停下来 6 秒以上就会当作写完了。所以收下之后再看十分钟，越看越少。又变过的，安静一分钟之后再识别一次，还没有写完的再等十分钟。已入库和等着确认的不重新识别，只把记下的大小和内容换成写完之后的，不然以后会当成换过。类别是按里面的内容猜的，也跟着换，用户自己选过的不动。这期间扫描过一遍、存储断开又接上了的接着看，断开的时间不算在里面，挂载点里同名的不算。下载工具写完之后才改成真正的名字，所以改了名的跟到新的名字上接着看，没有收到通知、核对时才发现的也一样。更新的那一刻存储可能正好没有答复，所以变过的看完之后再对一遍。删掉、换掉的由收到通知的那一边管。两边同时发现同一个变化时，先来的收下，后来的不再提交。先来的那一边因为用户移除过而没有提交的，不算收下。

只换能证明还是原来那些、只是写长了的（`SeenFile.HasOnlyGrown`）。登记的时候，记下的每一个文件都带着自己的标识、大小和修改时间，再核对时逐个去找。变过的要标识一样、没有变短，在里面改了名字的也算。没有变过的，大小和时间都要一样，标识明确是另一个的不算。后来放进来的不管。一个只能抵一个，所以两首一样长的删掉一首，或者换成一样长的另一首，都看得出来。比全部的百分之一还小的不管，下载工具会在旁边放一个记着进度的文件，写完了自己删掉。文件夹还是那一个，不能说明里面没有换。里面的歌换成了别的、入口和另一部互换过的，还有存储不提供标识、或者标识证明不了的（Windows 上的 FAT、exFAT 和 Samba），分不清是写完了还是换掉了，都留着原来的记录，请用户核对。标识和里面的内容是分几次读的，所以核对前后各读一遍，不一样的不换，不会把两个文件的拼在一起。写入时来源的位置、入口和记录要和读之前一样，用户正好改选了入口的重新看。大小不是用户填的，这期间打开着编辑窗口的照样能保存。入库时也用现在记着的，写完之前就打开了待入库页面的不会又换回一半的。macOS 上接着写的时候，系统会再说一次“新增”，过了一会儿、改了别的属性也会，收下之后没有变过的不用再来一遍。

是不是同一个文件夹先看标识，说明不了时看第一层的内容（`FolderMonitor.IsSameFolder`）：

| 两次的标识 | 常见的情况 | 算同一个文件夹 |
|---|---|---|
| 文件编号和创建时间都一样 | 同一块存储重新接上 | 是 |
| 都没有，或者只有一样变了 | NFS、FAT 不提供，往 Samba 的文件夹里放东西会改变创建时间 | 上次有的大部分还在 |
| 都变了，或者只有一次有 | 挂载点和接上的存储，把整个库拷到了新硬盘上 | 上次有的大部分还在，现在的大部分也是上次就有的 |

已经在排队的不再提交，还没有结论的改名先处理完。手动补扫和恢复补扫串行执行。枚举或查询失败会再次安排恢复。删除、断开和空目录均不触发自动删库。

启动时的扫描、用户让它做的扫描因为存储断开没能进行时，由 `ScanWhenReady` 记下来，文件夹读得到之后先补上这次扫描。它和原来的扫描规则相同，上次没能识别、扫描又不会收的来源也再试一次。补上之后不再逐个补交新路径。扫描进行过、但什么都没有找到的（`afterRecovery: true`），等文件夹断开再恢复之后才补，这样空的挂载点接上存储之后还会按完整的规则扫描一遍。挂载点里放着别的东西时扫描找得到内容，不会再扫描一遍，上次没能识别、这次又看不到的来源由 `RetryWhenSeen` 记下来，恢复之后各再试一次。

监控的回调访问磁盘同样经过 `StorageProbe`。等文件写完时同时检查的最多 8 个，存储断开时不会占满后台线程，其他页面和退出程序不受影响。

`StopAsync` 停止指定目录的监控，取消重试并等待已登记的回调结束。回调卡在没有答复的存储上时最多等 10 秒，不让停止监控和退出程序跟着卡住。按任务编号取消时直接停止匹配的实例，旧任务无法借同一路径停止新注册。已经交给后台队列的识别任务继续按队列规则执行。

监控目录内的改名由 `OnFileRenamedAsync` 作为一个事件处理，库记录跟随到新路径。接连几次改名、处理之前存储断开，也能跟到对的位置，详见[来源改名与移动](media-identification-flow.md#来源改名与移动)。

## 进度报告系统

`TaskProgressService` 在内存中保存进度。已结束的任务最多保留 200 组（一个根任务连同它的子任务算一组），超出时淘汰最早结束的。仍在运行或还有子任务在运行的组、以及文件夹监控不参与淘汰。执行历史另由 `UnifiedTaskService` 保留最近 1,000 条。

使用 [IProgressReporter](../../NineKgTools.Core/Core/Services/Tasks/Interfaces/IProgressReporter.cs) 上报阶段和消息。下面展示单项任务在 `ExecuteAsync` 内的处理顺序。识别和写入都应接收取消令牌，写入提交后返回真实结果。

```csharp
await progressReporter.StartAsync("开始识别", totalItems: 1);
await progressReporter.PhaseAsync("识别并保存", 10);
var media = await IdentifyAsync(progressReporter, cancellationToken);
if (media == null)
{
    var failure = TaskResult.CreateFailure(TaskId, TaskName, "未找到匹配项", failedCount: 1);
    failure.Retryable = false; // 仅适用于已确认无匹配的情况
    return failure;
}
return TaskResult.CreateSuccess(TaskId, TaskName, "识别完成", processedItems: 1);
```

在真实识别任务中还需检查站点诊断，将暂时异常与明确无匹配分开。观察者实现 `ITaskProgressObserver.OnProgressUpdateAsync(TaskProgress progress)`。订阅方关闭时应取消订阅。单个观察者抛出异常时会记录日志，其他订阅者仍可收到更新。

## Hangfire集成

[TaskWorkers](../../NineKgTools.Core/Core/Hosting/TaskWorkers.cs) 定义两个宿主共用的配置。每个宿主启动两组工作线程。

| 任务 | 队列 | 工作线程 |
|---|---|---|
| 单项识别及其重试 | `identification` | 读取 `max_concurrent_identification_tasks`，最少 1 个 |
| 批次派发、目录监控和定时任务 | `critical`、`high`、`default`、`low`、`background` | `Environment.ProcessorCount * 2` |

初次提交与重试使用同一队列路由。通过任务服务立即执行单项识别时也会获取同一个并发名额。立即执行入口只接收 `IExecutableTask`。显式无匹配、仅缓存未命中、输入错误、人工冲突和主动取消不会重试。可重试的失败按配置次数指数退避，首次延迟 5 秒。

Web 和桌面端都使用内存存储。程序重启后按配置重新扫描目录，临时作业和执行历史不跨进程恢复。两个宿主统一调用 `TaskWorkers.AddTaskWorkers` 注册内存队列、重试过滤器和工作线程。升级前从 YAML 中删除 `database.hangfire_path`。

## 任务配置

完整设置见[配置参考](../reference/config.md)和[示例文件](../../Config/config.example.yaml)。下例将识别并发设为 1，便于观察批次派发和单项任务之间的关系。

```yaml
tasks:
  scheduled_tasks:
    - name: CacheCleanup
      type: CacheCleanup
      cron: "0 0 * * *"
      enabled: true
  retry_count: 1
  max_concurrent_identification_tasks: 1
```

定时任务的调度跟随配置：`UnifiedTaskService` 启动时登记一次，之后每次 `ConfigStore` 保存配置都会按最新内容重新套用。启用且 Cron 有效的任务新增或更新调度，被停用、被删除或表达式无效的任务取消调度，没有变化的任务不会被重新登记。手动执行时使用的参数也来自最新配置。界面上的修改不需要重启，直接手改 `config.yaml` 仍需重启后才会读到。

`TagVectorSync` 和 `MediaVectorSync` 通过同一个[参数解析器](../../NineKgTools.Core/Core/Services/Tasks/ScheduledTasks/VectorSyncOptions.cs)处理批量大小、强制更新和孤立向量清理。清理默认关闭。手动运行和定时运行遵循相同的[清理条件](ai-system.md#53-孤立向量清理)。

## 数据模型

| 类型 | 读取时应关注的字段 |
|---|---|
| [TaskResult](../../NineKgTools.Core/Core/Models/Tasks/TaskResult.cs) | `Status` 由 `Success` 和 `Cancelled` 推导。`Retryable` 决定失败后是否可再尝试 |
| [TaskProgress](../../NineKgTools.Core/Core/Models/Tasks/TaskProgress.cs) | 业务状态、重试次数、三类结果计数、日志和当前诊断。子任务树供界面展示 |
| [TaskExecutionStatus](../../NineKgTools.Core/Core/Models/Tasks/TaskExecutionStatus.cs) | 调度期间使用 `Pending`、`Running`、`Retrying`。批次最终使用 `Succeeded`、`Failed` 或 `Cancelled` |
| [TaskExecutionInfo](../../NineKgTools.Core/Core/Services/Tasks/UnifiedTaskService.cs) | 最终结果、起止时间、处理数量及诊断快照。每个宿主最多保留最近完成的 1,000 条 |

## 开发指南

在已有 `IServiceScopeFactory`、`UnifiedTaskService` 和 `TaskMetadataStore` 的调用方中，可以这样提交批次并等待最终结果。普通页面提交后即可按业务 ID 显示进度，只有需要等待结果才能退出的调用方才需要等待。

```csharp
var batch = new BatchSourceIdentificationTask(scopeFactory, folderPath);
var jobId = await taskService.SubmitParentTaskAsync(batch, cancellationToken);
await metadata.WaitForCompletionAsync(batch.TaskId, TimeSpan.FromMinutes(15));
var status = progressService.GetProgress(batch.TaskId)?.Status;
```

`WaitForCompletionAsync` 的超时只结束本次等待。要主动停止批次，请调用 `await taskService.CancelByIdAsync(batch.TaskId)`。父任务收到取消后会向运行中的子任务发出信号，已经提交的写入继续计入成功。

## 最佳实践

- 发起新的识别时创建新的任务对象。单项任务经 `SubmitTaskAsync` 入队，立即执行使用 `ExecuteTaskImmediatelyAsync`，后者直接返回本次结果。
- 为每次涉及数据库的操作创建作用域。让可重试的工作具备幂等性，避免重复派发导致覆盖。
- 不要从 Hangfire 作业完成状态推断业务成功。排查故障时将业务 ID、当前作业 ID 和重试次数结合起来看。
- 修改路由、回调或取消逻辑后运行[调度集成测试](../../NineKgTools.Tests/IntegrationTests/Library/BatchSchedulingTests.cs)。验收范围见[阶段 D 分支验证](../development/refactoring-verification.md#阶段-d-分支验证)。

# 本地自动化扩展（0.2.0-local）

## 建模执行规范

仓库根目录 `AGENTS.md` 是本地建模规范的单一来源，构建时嵌入桥接程序集。MCP 初始化的 server instructions、连接结果及 `get_modeling_preferences` 的 `drawingAndEditabilityPolicy` 均包含该规范，无须客户端另行读取本机文件。修改后需重新构建和部署，并重启 Hub、重连客户端才能加载；仅修改 Markdown 不会更新已运行服务。

规范要求全部三视图及附加剖视/截面对应、尺寸依据可追溯、优先实体引用、正确拉伸终止与合并、可编辑的草图和特征，以及必要的 Computer Use 检查。它是工作流程要求，不是已实现的自动图纸识别或几何合格判定。

实现 Toolbox、模型参数读写、批量作业与检查点、参数来源记录、自动交付清理。原有诊断工具保持不变。

## 工具入口

| 用途 | 工具 |
| --- | --- |
| 搜索和查看 Toolbox 模板 | `search_toolbox_templates`、`describe_toolbox_template` |
| 生成标准件或直齿轮 | `create_toolbox_part`、`create_toolbox_spur_gear` |
| 读取尺寸、方程、配置、特征 | `get_model_parameters` |
| 修改尺寸与方程 | `set_model_dimensions`、`set_model_equation` |
| 特征压缩、解压缩、重命名 | `set_model_feature_state` |
| 配置激活、复制、重命名 | `manage_model_configuration` |
| 记录确定值、推定值和假设值 | `set_parameter_sources`、`get_parameter_sources` |
| 创建和读取建模作业 | `start_modeling_job`、`get_modeling_job` |
| 检查点和恢复 | `create_modeling_checkpoint`、`restore_modeling_checkpoint` |
| 批量执行 | `execute_modeling_batch` |
| 导出并清理 | `deliver_modeling_job`、`cleanup_modeling_job` |

所有 COM 调用都经过 Hub 的同一 STA 队列。一个批次执行期间，其他 MCP 会话不能插入 COM 建模操作。

## 齿轮曲线的建模要求

本地MCP的server instructions、连接返回值及`get_modeling_preferences`内置以下要求，后者另提供结构化`gearCurvePolicy`：

- 解析齿廓默认使用SolidWorks原生“方程式驱动的曲线”。圆柱直齿、斜齿的渐开线应保留可编辑的参数方程、基圆半径及参数范围；可使用`ISketchManager.CreateEquationSpline2`等原生接口。
- “按渐开线方程计算采样点，再调用`CreateSpline2`等接口插值”仍是采样样条，不等同于原生方程式驱动曲线，不得混称。
- 不得静默改用采样样条、折线、Toolbox近似齿形或近似放样齿。当前工具缺少方程曲线入口时，应解决或说明能力限制，不能据此默认退回采样曲线。此规则不会自动新增方程曲线MCP工具。
- 数学模型必须与齿轮类型相符；平面渐开线不能自动当作精确锥齿轮展成齿面。图纸参数不兼容或精确齿面不可构造时，建模前明确说明。
- 近似齿形必须提前取得用户针对当前零件及具体近似方法的明确同意；某个零件的近似授权不延伸到后续零件。
- 说明中记录方程、单位、坐标变换、参数范围及齿面生成方法。交付前检查原生曲线类型和保留的方程，不能只凭重建成功就声称齿形准确。

## 1. 从 Toolbox 生成独立齿轮

先搜索 `query="spur gear"`，需要时指定 `rootPath="D:\\SOLIDWORKS Data"`。`describe_toolbox_template` 使用临时副本读取模板，结束后关闭并移除副本。

`create_toolbox_spur_gear` 参数示例：

```json
{
  "outputPath": "E:\\chat\\output\\gear-source.sldprt",
  "moduleMm": 1,
  "teeth": 190,
  "faceWidthMm": 16,
  "pressureAngleDeg": 20,
  "boreDiameterMm": 14,
  "hubDiameterMm": 24,
  "overallLengthMm": 46,
  "hubStyle": "bothSides"
}
```

`teeth` 是完整齿轮齿数。`hubStyle` 可选 `none`、`oneSide`、`bothSides`；无轮毂时总长等于齿宽。孔径为 0 时压缩中心孔特征。生成器内部处理 Toolbox 用角度维度存储齿数的特殊编码。

此工具保留 Toolbox 原生齿形近似，不自动替换成原生方程式驱动渐开线。因此用于齿形建模时必须遵循上述规则，先取得用户针对该零件的近似授权。输出文件必须不存在，不能覆盖模板或写入 Toolbox 的 `browser` 库目录。生成的工作配置使用与实际齿轮参数对应的名称；模板的其他配置可能仍保留。

其他 Toolbox 零件可先读取模板，再通过 `create_toolbox_part` 提交 `changesJson`：

```json
[{"name":"Width@HoldingSke","value":16,"unit":"mm"}]
```

## 2. 参数与方程

`get_model_parameters` 返回当前配置的尺寸（原生值和可读值）、方程、特征压缩状态及配置名称。尺寸写入支持 `mm`、`m`、`deg`、`rad`、`count` 和 `native`，并检查维度类型。`native` 仅用于调用者明确理解的模板编码。

`set_model_dimensions` 在当前配置中写入。批量尺寸先全部校验；写入失败会尝试恢复旧值。完整几何恢复应使用作业检查点。

`set_model_equation` 的 `index=-1` 表示新增，例如 `"MCP_Width" = 16mm`；已有索引表示修改。使用 SolidWorks 方程语法，并明确单位。`scope=auto` 对尺寸方程使用当前配置，对全局变量赋值使用所有配置（SolidWorks API 的要求）；也可显式指定 `current` 或 `all`。多配置下编辑旧版模板方程可能需要 `scope=all`，结果会返回实际作用范围。

## 3. 参数来源

```json
[
  {"name":"Width@HoldingSke","value":16,"unit":"mm","sourceKind":"specified","sourceReference":"工程图剖视图，齿宽16"},
  {"name":"RecessRadius","value":78,"unit":"mm","sourceKind":"assumed","sourceReference":"工程图正视图","reason":"未标注尺寸，暂按图形比例估计"}
]
```

`sourceKind` 可选 `specified`（明确标注）、`inferred`（推定）、`assumed`（暂定）。后两类必须给出 `reason`；所有记录都需要 `sourceReference`。记录保存在原生文件自定义属性 `MCP.ParameterSources.v1`，需要保存文件才能落盘。

来源工具只记录元数据，不修改几何；改变几何后，应更新对应来源记录。交付时同时导出参数快照和来源，不自动把未记录的尺寸声明成图纸确定值。

## 4. 批量建模与回退

`start_modeling_job(name, outputDirectory?)` 从当前已保存过的 **Part 零件**创建独立工作副本，原始文件不被覆盖。需要先退出草图编辑。当前不支持装配体或工程图作业。

本地建模约定内置在MCP中：默认输出目录为 `E:\chat\output\ChatGPT_SolidWorks建模`，每个项目使用独立子目录。省略 `outputDirectory` 时使用该目录，显式指定时尊重用户选择。`get_modeling_preferences` 无需连接SolidWorks即可读取约定；MCP初始化的server instructions及连接返回值也包含相同规则，不依赖工作区根目录的AGENTS.md。

交付保留原生模型、STEP、有效预览、参数来源和说明。成功交付后清理本任务拥有的无用临时文件；`deliver_modeling_job` 默认清理它登记的 `.work` 副本和检查点。额外临时脚本、种子和失败版本只能由创建它们的任务单独追踪清理；不递归清扫总输出目录、不删除真实依赖或其他项目，交付失败时保留恢复文件。

作业生成唯一子目录 `name-<id前8位>`；工作零件和检查点位于其中的 `.work`。清单保存在 `%LOCALAPPDATA%\SolidWorksMcp\jobs`，通过 `get_modeling_job` 查询。

工作副本使用独立文件名，避免 SolidWorks 同名文档冲突；若最终文件名与另一个已打开文档重名，交付文件名会加上作业 ID 前缀片段，实际路径以返回的清单为准。

`execute_modeling_batch` 的 `stepsJson` 示例：

```json
[
  {"id":"plane","operation":"select_by_name","arguments":{"name":"Plane3","type":"PLANE"}},
  {"id":"sketch","operation":"insert_sketch","arguments":{"name":"HoleSketch"}},
  {"id":"circle","operation":"add_circle","arguments":{"cx":0.03,"cy":0.03,"radius":0.002}},
  {"id":"finish","operation":"finish_sketch","arguments":{}},
  {"id":"cut","operation":"extrude_cut","arguments":{"depth":0.02,"endCondition":1,"flipDirection":true},"checkpointAfter":true}
]
```

草图坐标、半径和特征深度沿用现有工具的 **米**；尺寸编辑通过 `unit` 显式指定单位。方向应结合所选基准面和零件位置确定，示例并不适用于所有模型。

支持操作：`select_by_name`、`clear_selection`、`insert_sketch`、`finish_sketch`、`add_point`、`add_line`、`add_circle`、`add_rectangle`、`add_arc`、`add_polygon`、`add_text`、`extrude`、`extrude_cut`、`revolve`、`fillet`、`chamfer`、`shell`、`set_dimensions`、`set_equation`、`set_feature_state`、`configure`、`set_parameter_sources`、`rebuild`、`checkpoint`。

批次开始、成功结束以及指定 `checkpointAfter=true` 的阶段会保存检查点。检查点必须在草图关闭后建立；批次不能以未关闭的草图结束。步骤失败立即停止，默认恢复最近一个成功检查点，返回失败步骤、恢复点及回退错误。`rollbackOnFailure=false` 会保留失败现场。

回退只关闭和替换作业工作副本，不覆盖源零件或关闭其他文档。失败作业保留检查点供恢复。批次不执行任意 C#、宏、脚本或终端命令。

## 5. 自动交付和清理

`deliver_modeling_job(jobId, frontPlaneName, cleanupTemporaryFiles=true)` 生成：

- 原生 `.sldprt` 与 `.step`。
- `preview-isometric.png`、`preview-front.png`。
- `parameters.json`：参数快照和来源。
- `model-notes.md`：来源及假设说明。

`frontPlaneName` 可指定正视预览所对正的基准面，例如部分 Toolbox 齿轮使用 `Plane3`；省略时使用文档标准前视图。全部导出成功后打开最终原生零件，才清理已登记的 `.work` 临时文件。

`cleanup_modeling_job` 默认 `dryRun=true`，列出可清理文件；设为 `false` 执行。不会递归删除工作目录，不删除未登记文件，不清理失败或未完成的作业，不经过符号链接或目录联接删除文件。清理失败会记录 `cleanupError` 并保留已完成交付状态。

## 验证

单元测试：`dotnet test bridge/SolidWorksBridge.Tests/SolidWorksBridge.Tests.csproj -c Release --filter "Category!=Integration"`。

实机 MCP 验收：`python scripts/test-automation.py --exe <新版EXE绝对路径> --output <尚不存在的验收目录>`。需要运行新版 Hub 和已授权的 SolidWorks；结果写入验收目录内的 `acceptance-report.json`，不会改动用户原模型或 Toolbox 模板。

复用现有零件验证批量作业、回退、来源记录、导出及清理：`python scripts/test-existing-part.py --exe <新版EXE绝对路径> --part <现有测试零件绝对路径> --output <验收目录>`。该模式从现有零件创建隔离作业，不再生成 Toolbox 齿轮，也不调用参数修改接口。

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
#if NET10_0 || NET11_0
using Microsoft.OpenApi;
#else
using Microsoft.OpenApi.Models;
#endif
using SignalRSwaggerGen.Attributes;
using SignalRSwaggerGen.Enums;
using SignalRSwaggerGen.Utils;
using SignalRSwaggerGen.Utils.Comparison;
using SignalRSwaggerGen.Utils.XmlComments;
using Swashbuckle.AspNetCore.SwaggerGen;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using System.Xml.Serialization;

namespace SignalRSwaggerGen
{
	internal sealed class SignalRSwaggerGen : IDocumentFilter
	{
		private static readonly SignalRReturnAttributeComparer _returnAttributeComparer = new SignalRReturnAttributeComparer();
		private readonly SignalRSwaggerGenOptions _options;
		private readonly List<XmlComments> _xmlComments;

		public SignalRSwaggerGen(SignalRSwaggerGenOptions options)
		{
			_options = options ?? throw new ArgumentNullException(nameof(options));
			if (_options.Assemblies.Count == 0) _options.ScanAssembly(Assembly.GetEntryAssembly());
			_xmlComments = new List<XmlComments>();
			LoadXmlComments();
		}

		public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
		{
			var hubs = GetHubs();
			foreach (var hub in hubs)
			{
				var xmlComments = GetXmlComments(hub);
				ProcessHub(swaggerDoc, context, hub, xmlComments);
			}
		}

		private void ProcessHub(
			OpenApiDocument swaggerDoc,
			DocumentFilterContext context,
			Type hub,
			XmlComments xmlComments)
		{
			var hubAttribute = hub.GetCustomAttribute<SignalRHubAttribute>();
			if (!HubShouldBeDisplayedOnDocument(context, hubAttribute)) return;
			var hubXml = GetHubXml(hub, xmlComments);
			var hubPath = GetHubPath(hub, hubAttribute);
			var hubTag = GetHubTag(hub, hubAttribute, hubXml);
			var hubDescription = GetHubDescription(hubAttribute, hubXml);
			var methods = GetHubMethods(hub, hubAttribute);
			var methodAttributes = methods.ToDictionary(x => x, x => x.GetCustomAttribute<SignalRMethodAttribute>());
			var methodNames = methods.ToDictionary(x => x, x => GetMethodName(x, hubAttribute, methodAttributes[x]));
#if NET10_0 || NET11_0
			swaggerDoc.Tags ??= new HashSet<OpenApiTag>();
#endif
			swaggerDoc.Tags.Add(new OpenApiTag { Name = hubTag, Description = hubDescription });
			foreach (var method in methods.OrderBy(x => methodNames[x]))
			{
				ProcessMethod(
					swaggerDoc,
					context,
					hub,
					hubAttribute,
					hubPath,
					hubTag,
					method,
					methodAttributes,
					methodNames,
					xmlComments);
			}
		}

		private void ProcessMethod(
			OpenApiDocument swaggerDoc,
			DocumentFilterContext context,
			Type hub,
			SignalRHubAttribute hubAttribute,
			string hubPath,
			string hubTag,
			MethodInfo method,
			Dictionary<MethodInfo, SignalRMethodAttribute> methodAttributes,
			Dictionary<MethodInfo, string> methodNames,
			XmlComments xmlComments)
		{
			var methodAttribute = methodAttributes[method];
			var methodName = methodNames[method];
			var methodIsPolymorphic = MethodIsPolymorphic(methodName, methodNames);
			var methodParams = GetMethodParams(method, hubAttribute, methodAttribute);
			var methodPath = GetMethodPath(hubPath, methodName, methodParams.Length, methodIsPolymorphic);
			var methodReturnParam = method.ReturnParameter;
			var operationType = GetOperationType(methodAttribute);
			var methodXml = GetMethodXml(method, xmlComments);
			var summary = GetMethodSummary(hubAttribute, methodAttribute, methodXml);
			var description = GetMethodDescription(hubAttribute, methodAttribute, methodXml);
			var methodTag = GetMethodTag(hubTag, methodAttribute);
			AddOpenApiPath(
				swaggerDoc,
				context,
				hub,
				hubAttribute,
				methodTag,
				methodPath,
				operationType,
				summary,
				description,
				methodParams,
				methodReturnParam,
				method,
				methodAttribute,
				methodXml);
		}

		private void AddOpenApiPath(
			OpenApiDocument swaggerDoc,
			DocumentFilterContext context,
			Type hub,
			SignalRHubAttribute hubAttribute,
			string tag,
			string methodPath,
			Operation operationType,
			string summary,
			string description,
			IEnumerable<ParameterInfo> methodParams,
			ParameterInfo methodReturnParam,
			MethodInfo method,
			SignalRMethodAttribute methodAttribute,
			MemberElement methodXml)
		{
			var operation = new OpenApiOperation
			{
				Summary = summary,
				Description = description,
				Tags = ToOpenApiTags(tag),
				Parameters = ToOpenApiParameters(swaggerDoc, context, hubAttribute, tag, methodPath, operationType, summary, description, methodParams, methodXml),
				RequestBody = GetOpenApiRequestBody(swaggerDoc, context, hubAttribute, tag, methodPath, operationType, summary, description, methodParams, methodXml),
				Responses = ToOpenApiResponses(context, methodReturnParam),
				Security = GetOpenApiSecurityRequirements(hub, method),
				Deprecated = MethodIsDeprecated(hub, hubAttribute, method, methodAttribute),
			};
			swaggerDoc.Paths.Add(
				methodPath,
				new OpenApiPathItem
				{
#if NET10_0 || NET11_0
					Operations = new Dictionary<HttpMethod, OpenApiOperation>
					{
						{
							ToHttpMethod(operationType),
							operation
						}
					}
#else
					Operations = new Dictionary<OperationType, OpenApiOperation>
					{
						{
							(OperationType)operationType,
							operation
						}
					}
#endif
				});
			var apiDescription = GetMethodApiDescription(tag, methodPath, operationType, summary, description);
			ApplyOperationFilters(operation, swaggerDoc, context, method, apiDescription);
		}

#if NET10_0 || NET11_0
		private static HashSet<OpenApiTagReference> ToOpenApiTags(string tag)
		{
			return new HashSet<OpenApiTagReference> { new OpenApiTagReference(tag) };
		}
#else
		private static List<OpenApiTag> ToOpenApiTags(string tag)
		{
			return new List<OpenApiTag> { new OpenApiTag { Name = tag } };
		}
#endif

		private List<OpenApiSecurityRequirement> GetOpenApiSecurityRequirements(Type hub, MethodInfo method)
		{
			if (_options.DisableSecurity
				|| hub.GetCustomAttribute<AllowAnonymousAttribute>() != null
				|| method.GetCustomAttribute<AllowAnonymousAttribute>() != null)
				return new List<OpenApiSecurityRequirement> { new OpenApiSecurityRequirement() };

			var authorizeAttributes = method.GetCustomAttributes<AuthorizeAttribute>();
			if (!authorizeAttributes.Any())
				authorizeAttributes = hub.GetCustomAttributes<AuthorizeAttribute>();

			var securitySchemes = authorizeAttributes
				.SelectMany(x => x.AuthenticationSchemes
					?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
					?? Enumerable.Empty<string>())
				.Select(x => x.Trim())
				.Distinct()
#if NET10_0 || NET11_0
				.Select(x => new OpenApiSecuritySchemeReference(x))
#else
				.Select(x => new OpenApiSecurityScheme
				{
					Reference = new OpenApiReference
					{
						Type = ReferenceType.SecurityScheme,
						Id = x,
					},
				})
#endif
				.ToList();

			if (securitySchemes.Count == 0)
				return _options.SecurityRequirements.Count != 0
					? _options.SecurityRequirements.ToList()
					: _options.DisregardOtherSecurityRequirements
						? new List<OpenApiSecurityRequirement> { new OpenApiSecurityRequirement() }
						: null;

			var securityRequirement = new OpenApiSecurityRequirement();
			foreach (var securityScheme in securitySchemes)
			{
#if NET10_0 || NET11_0
				securityRequirement.Add(securityScheme, []);
#else
				securityRequirement.Add(securityScheme, Array.Empty<string>());
#endif
			}

			return new List<OpenApiSecurityRequirement> { securityRequirement };
		}

#if NET10_0 || NET11_0
		private List<IOpenApiParameter> ToOpenApiParameters(
#else
		private List<OpenApiParameter> ToOpenApiParameters(
#endif
			OpenApiDocument swaggerDoc,
			DocumentFilterContext context,
			SignalRHubAttribute hubAttribute,
			string tag,
			string methodPath,
			Operation operationType,
			string methodSummary,
			string methodDescription,
			IEnumerable<ParameterInfo> parameters,
			MemberElement methodXml)
		{
			return parameters
				.Where(x =>
					!x.IsFromBody()
					&& !x.IsFromForm()
					&& !GetParamType(x, x.GetCustomAttribute<SignalRParamAttribute>()).IsFormFile())
				.Select(param =>
				{
					var paramXml = methodXml?.Params?.FirstOrDefault(x => x.Name == param.Name);
					var paramAttribute = param.GetCustomAttribute<SignalRParamAttribute>();
					var paramDescription = GetParamDescription(hubAttribute, paramAttribute, paramXml);
					var paramType = GetParamType(param, paramAttribute);
					var deprecated = ParamIsDeprecated(param, paramAttribute);
					var isRequired = ParamIsRequired(param, paramAttribute);
					var parameter = new OpenApiParameter
					{
						Name = param.Name,
						In = ParameterLocation.Query,
						Description = paramDescription,
						Schema = GetOpenApiSchema(context, paramType),
						Deprecated = deprecated,
						Required = isRequired,
					};
					var apiDescription = GetParameterApiDescription(tag, methodPath, operationType, methodSummary, methodDescription, param, paramType, paramDescription);
					ApplyParameterFilters(parameter, swaggerDoc, context, param, apiDescription);
#if NET10_0 || NET11_0
					return (IOpenApiParameter)parameter;
#else
					return parameter;
#endif
				})
				.ToList();
		}

		private OpenApiRequestBody GetOpenApiRequestBody(
			OpenApiDocument swaggerDoc,
			DocumentFilterContext context,
			SignalRHubAttribute hubAttribute,
			string tag,
			string methodPath,
			Operation operationType,
			string methodSummary,
			string methodDescription,
			IEnumerable<ParameterInfo> parameters,
			MemberElement methodXml)
		{
			var param = parameters.FirstOrDefault(x =>
				x.IsFromBody()
				|| x.IsFromForm()
				|| GetParamType(x, x.GetCustomAttribute<SignalRParamAttribute>()).IsFormFile());

			if (param == null) return null;

			var paramXml = methodXml?.Params?.FirstOrDefault(x => x.Name == param.Name);
			var paramAttribute = param.GetCustomAttribute<SignalRParamAttribute>();
			var paramDescription = GetParamDescription(hubAttribute, paramAttribute, paramXml);
			var paramType = GetParamType(param, paramAttribute);
			var isFromForm = param.IsFromForm();
			var isFormFile = paramType.IsFormFile();
			var isFormData = isFromForm || isFormFile;
			var isRequired = ParamIsRequired(param, paramAttribute);

			var schema = GetRequestBodyOpenApiSchema(context, param, paramType, isFromForm, isFormFile);
			var mediaType = GetOpenApiMediaType(schema, param, isFromForm, isFormFile);
			var requestBody = new OpenApiRequestBody
			{
				Description = paramDescription,
				Content = GetContentByMediaType(mediaType, isFormData),
				Required = isRequired,
			};

			var apiDescription = GetParameterApiDescription(tag, methodPath, operationType, methodSummary, methodDescription, param, paramType, paramDescription);
			ApplyRequestBodyFilters(requestBody, swaggerDoc, context, apiDescription);

			return requestBody;
		}

		private static OpenApiResponses ToOpenApiResponses(DocumentFilterContext context, ParameterInfo returnParam)
		{
			if (returnParam.GetCustomAttribute<SignalRHiddenAttribute>() != null) return null;
			var responses = new OpenApiResponses();
			var returnAttributes = returnParam.GetCustomAttributes<SignalRReturnAttribute>().Distinct(_returnAttributeComparer).ToList();
			if (returnAttributes.Count == 0) returnAttributes.Add(new SignalRReturnAttribute());
			foreach (var returnAttribute in returnAttributes)
			{
				var responseType = returnAttribute.ReturnType ?? returnParam.ParameterType;
				if (!TryGetReturnType(responseType, out responseType)) continue;
				var mediaType = new OpenApiMediaType
				{
					Schema = GetOpenApiSchema(context, responseType)
				};
				responses.Add(
					returnAttribute.StatusCode.ToString(),
					new OpenApiResponse
					{
						Description = returnAttribute.Description,
						Content = GetContentByMediaType(mediaType, false)
					});
			}
			return responses;
		}

		private static bool MethodIsDeprecated(
			Type hub,
			SignalRHubAttribute hubAttribute,
			MethodInfo method,
			SignalRMethodAttribute methodAttribute)
		{
			return hub.GetCustomAttribute<ObsoleteAttribute>() != null
				|| method.GetCustomAttribute<ObsoleteAttribute>() != null
				|| (hubAttribute?.Deprecated ?? false)
				|| (methodAttribute?.Deprecated ?? false);
		}

#if NET10_0 || NET11_0
		private static IOpenApiSchema GetRequestBodyOpenApiSchema(
			DocumentFilterContext context,
			ParameterInfo param,
			Type paramType,
			bool isFromForm,
			bool isFormFile)
		{
			return isFromForm
				? new OpenApiSchema
				{
					Type = JsonSchemaType.Object,
					Properties = paramType
						.GetProperties(ReflectionUtils.PublicInstance)
						.ToDictionary(x => x.Name, x => GetOpenApiSchema(context, x.PropertyType))
				}
				: isFormFile
					? new OpenApiSchema
					{
						Type = JsonSchemaType.Object,
						Properties = new Dictionary<string, IOpenApiSchema>
						{
							{
								param.Name,
								GetOpenApiSchema(context, paramType)
							}
						}
					}
					: GetOpenApiSchema(context, paramType);
		}
#else
		private static OpenApiSchema GetRequestBodyOpenApiSchema(
			DocumentFilterContext context,
			ParameterInfo param,
			Type paramType,
			bool isFromForm,
			bool isFormFile)
		{
			return isFromForm
				? new OpenApiSchema
				{
					Type = "object",
					Properties = paramType
						.GetProperties(ReflectionUtils.PublicInstance)
						.ToDictionary(x => x.Name, x => GetOpenApiSchema(context, x.PropertyType))
				}
				: isFormFile
					? new OpenApiSchema
					{
						Type = "object",
						Properties = new Dictionary<string, OpenApiSchema>
						{
							{
								param.Name,
								GetOpenApiSchema(context, paramType)
							}
						}
					}
					: GetOpenApiSchema(context, paramType);
		}
#endif

#if NET10_0 || NET11_0
		private static IOpenApiSchema GetOpenApiSchema(DocumentFilterContext context, Type type)
		{
			if (!context.SchemaRepository.TryLookupByType(type, out OpenApiSchemaReference schema))
			{
				return context.SchemaGenerator.GenerateSchema(type, context.SchemaRepository);
			}
			return schema.Reference == null
				? schema
				: new OpenApiSchemaReference(schema.Reference.Id);
		}
#else
		private static OpenApiSchema GetOpenApiSchema(DocumentFilterContext context, Type type)
		{
			if (!context.SchemaRepository.TryLookupByType(type, out OpenApiSchema schema))
			{
				// invoke via reflection to bypass breaking change in SwaggerGen 6.3.0 and above
				var methodName = nameof(context.SchemaGenerator.GenerateSchema);
				var method = context.SchemaGenerator.GetType().GetMethod(methodName, ReflectionUtils.PublicInstanceMethod);
				var paramsCount = method.GetParameters().Length;
				var args = new object[paramsCount];
				args[0] = type;
				args[1] = context.SchemaRepository;
				schema = (OpenApiSchema)method.Invoke(context.SchemaGenerator, args);
			}
			return schema.Reference == null
				? schema
				: new OpenApiSchema
				{
					Reference = new OpenApiReference
					{
						Id = schema.Reference.Id,
						Type = ReferenceType.Schema,
					}
				};
		}
#endif

		private static OpenApiMediaType GetOpenApiMediaType(
#if NET10_0 || NET11_0
			IOpenApiSchema schema,
#else
			OpenApiSchema schema,
#endif
			ParameterInfo param,
			bool isFromForm,
			bool isFormFile)
		{
			return new OpenApiMediaType
			{
				Schema = schema,
				Encoding = isFromForm
					? schema.Properties.ToDictionary(x => x.Key, _ => new OpenApiEncoding { Style = ParameterStyle.Form })
					: isFormFile
						? new Dictionary<string, OpenApiEncoding>()
						{
							{
								param.Name,
								new OpenApiEncoding { Style = ParameterStyle.Form }
							}
						}
						: new Dictionary<string, OpenApiEncoding>(),
			};
		}

#if NET11_0
		private static Dictionary<string, IOpenApiMediaType> GetContentByMediaType(OpenApiMediaType mediaType, bool isFormData)
		{
			return isFormData
				? new Dictionary<string, IOpenApiMediaType>
				{
					{ "multipart/form-data", mediaType }
				}
				: new Dictionary<string, IOpenApiMediaType>
				{
					{ "application/json", mediaType },
					{ "text/json", mediaType },
					{ "text/plain", mediaType },
				};
		}
#else

		private static Dictionary<string, OpenApiMediaType> GetContentByMediaType(OpenApiMediaType mediaType, bool isFormData)
		{
			return isFormData
				? new Dictionary<string, OpenApiMediaType>
				{
					{ "multipart/form-data", mediaType }
				}
				: new Dictionary<string, OpenApiMediaType>
				{
					{ "application/json", mediaType },
					{ "text/json", mediaType },
					{ "text/plain", mediaType },
				};
		}
#endif

		private bool HubShouldBeDisplayedOnDocument(DocumentFilterContext context, SignalRHubAttribute hubAttribute)
		{
			var documentNames = hubAttribute.DocumentNames ?? _options.DocumentNames;
			return !documentNames.Any()
				|| documentNames.Contains(context.DocumentName);
		}

		private string GetHubPath(Type hub, SignalRHubAttribute hubAttribute)
		{
			var hubName = GetHubName(hub);
			var nameTransformer = hubAttribute.NameTransformer ?? _options.NameTransformer;
			if (nameTransformer != null) hubName = nameTransformer.Transform(hubName);
			if (hubAttribute.Path != null) return hubAttribute.Path.Replace(Constants.HubNamePlaceholder, hubName);
			return _options.HubPathFunc(hubName);
		}

		private static string GetHubName(Type hub)
		{
			var hubName = hub.IsInterface && hub.Name[0] == 'I'
				? hub.Name.Substring(1)
				: hub.Name;
			return hubName.Split('`')[0];
		}

		private string GetHubTag(Type hub, SignalRHubAttribute hubAttribute, MemberElement hubXml)
		{
			if (hubAttribute.Tag != null) return hubAttribute.Tag;
			if (!hubAttribute.XmlCommentsDisabled
				&& _options.UseHubXmlCommentsSummaryAsTag
				&& hubXml?.Summary?.Text != null) return hubXml.Summary.Text;
			return GetHubName(hub);
		}

		private string GetHubDescription(SignalRHubAttribute hubAttribute, MemberElement hubXml)
		{
			if (hubAttribute.Description != null) return hubAttribute.Description;
			if (!hubAttribute.XmlCommentsDisabled
				&& !_options.UseHubXmlCommentsSummaryAsTag
				&& _options.UseHubXmlCommentsSummaryAsTagDescription
				&& hubXml?.Summary?.Text != null) return hubXml.Summary.Text;
			return null;
		}

		private static bool MethodIsPolymorphic(string methodName, Dictionary<MethodInfo, string> methodNames)
		{
			return methodNames.Values.Count(x => x == methodName) > 1;
		}

		private static string GetMethodPath(
			string hubPath,
			string methodName,
			int methodParamsCount,
			bool methodIsPolymorphic)
		{
			var methodPathSuffix = methodIsPolymorphic ? new string(' ', methodParamsCount) : null;
			return $"{hubPath}/{methodName}{methodPathSuffix}";
		}

		private string GetMethodName(
			MethodInfo method,
			SignalRHubAttribute hubAttribute,
			SignalRMethodAttribute methodAttribute)
		{
			var methodName = methodAttribute == null
				? method.Name
				: methodAttribute.Name.Replace(Constants.MethodNamePlaceholder, method.Name);
			var nameTransformer = hubAttribute.NameTransformer ?? _options.NameTransformer;
			if (nameTransformer != null) methodName = nameTransformer.Transform(methodName);
			return methodName;
		}

		private static string GetMethodTag(string hubTag, SignalRMethodAttribute methodAttribute)
		{
			return methodAttribute?.Tag ?? hubTag;
		}

		private Operation GetOperationType(SignalRMethodAttribute methodAttribute)
		{
			var operationType = methodAttribute?.Operation ?? Operation.Inherit;
			if (operationType == Operation.Inherit) operationType = _options.Operation;
			return operationType;
		}

#if NET10_0 || NET11_0
		private static HttpMethod ToHttpMethod(Operation operationType)
		{
			return operationType switch
			{
				Operation.Get => HttpMethod.Get,
				Operation.Put => HttpMethod.Put,
				Operation.Post => HttpMethod.Post,
				Operation.Delete => HttpMethod.Delete,
				Operation.Options => HttpMethod.Options,
				Operation.Head => HttpMethod.Head,
				Operation.Patch => HttpMethod.Patch,
				Operation.Trace => HttpMethod.Trace,
				_ => throw new NotSupportedException($"Operation type '{operationType}' not supported"),
			};
		}
#endif

		private IEnumerable<Type> GetHubs()
		{
			return _options.Assemblies
				.SelectMany(a =>
					a.GetTypes()
					.Where(t =>
						t.GetCustomAttribute<SignalRHubAttribute>() != null
						&& t.GetCustomAttribute<SignalRHiddenAttribute>() == null));
		}

		private IEnumerable<MethodInfo> GetHubMethods(Type hub, SignalRHubAttribute hubAttribute)
		{
			IEnumerable<MethodInfo> methods = GetAllHubMethods(hub, hubAttribute);
			var autoDiscover = GetAutoDiscover(hubAttribute);
			switch (autoDiscover)
			{
				case AutoDiscover.None:
				case AutoDiscover.Params:
					methods = methods.Where(x => x.GetCustomAttribute<SignalRMethodAttribute>() != null);
					break;
				case AutoDiscover.Methods:
				case AutoDiscover.MethodsAndParams:
					break;
				default:
					throw new NotSupportedException($"Auto-discover option '{autoDiscover}' not supported");
			}
			return methods.Where(x => x.GetCustomAttribute<SignalRHiddenAttribute>() == null);
		}

		private MethodInfo[] GetAllHubMethods(Type hub, SignalRHubAttribute hubAttribute)
		{
			var hubMethodsScan = GetHubMethodsScan(hubAttribute);
			switch (hubMethodsScan)
			{
				case HubMethodsScan.Default:
					return hub.GetMethodsExcludingInherited();
				case HubMethodsScan.IncludeInherited:
					return hub.GetMethodsIncludingInherited(_options.DeclaringTypesOfMethodsToIgnore);
				default:
					throw new NotSupportedException($"Hub methods scan option '{hubMethodsScan}' not supported");
			}
		}

		private ParameterInfo[] GetMethodParams(
			MethodInfo method,
			SignalRHubAttribute hubAttribute,
			SignalRMethodAttribute methodAttribute)
		{
			var autoDiscover = GetAutoDiscover(hubAttribute, methodAttribute);
			IEnumerable<ParameterInfo> methodParams;
			switch (autoDiscover)
			{
				case AutoDiscover.None:
				case AutoDiscover.Methods:
					methodParams = method
						.GetParameters()
						.Where(x => x.GetCustomAttribute<SignalRParamAttribute>() != null);
					break;
				case AutoDiscover.Params:
				case AutoDiscover.MethodsAndParams:
					methodParams = method.GetParameters();
					break;
				default:
					throw new NotSupportedException($"Auto-discover option '{autoDiscover}' not supported");
			}
			return methodParams.Where(x => x.GetCustomAttribute<SignalRHiddenAttribute>() == null).ToArray();
		}

		private AutoDiscover GetAutoDiscover(SignalRHubAttribute hubAttribute)
		{
			var autoDiscover = hubAttribute.AutoDiscover;
			if (autoDiscover == AutoDiscover.Inherit) autoDiscover = _options.AutoDiscover;
			return autoDiscover;
		}

		private AutoDiscover GetAutoDiscover(SignalRHubAttribute hubAttribute, SignalRMethodAttribute methodAttribute)
		{
			var autoDiscover = methodAttribute?.AutoDiscover ?? AutoDiscover.Inherit;
			if (autoDiscover == AutoDiscover.Inherit) autoDiscover = hubAttribute.AutoDiscover;
			if (autoDiscover == AutoDiscover.Inherit) autoDiscover = _options.AutoDiscover;
			return autoDiscover;
		}

		private static string GetMethodSummary(
			SignalRHubAttribute hubAttribute,
			SignalRMethodAttribute methodAttribute,
			MemberElement methodXml)
		{
			var summary = methodAttribute?.Summary;
			if (summary != null) return summary;
			if (!hubAttribute.XmlCommentsDisabled) summary = methodXml?.Summary?.Text;
			return summary;
		}

		private static string GetMethodDescription(
			SignalRHubAttribute hubAttribute,
			SignalRMethodAttribute methodAttribute,
			MemberElement methodXml)
		{
			var description = methodAttribute?.Description;
			if (description != null) return description;
			if (!hubAttribute.XmlCommentsDisabled) description = methodXml?.Remarks?.Text;
			return description;
		}

		private static string GetParamDescription(
			SignalRHubAttribute hubAttribute,
			SignalRParamAttribute paramAttribute,
			ParamElement paramXml)
		{
			var description = paramAttribute?.Description;
			if (description != null) return description;
			if (!hubAttribute.XmlCommentsDisabled) description = paramXml?.Text;
			return description;
		}

		private static bool ParamIsDeprecated(ParameterInfo param, SignalRParamAttribute paramAttribute)
		{
			return param.GetCustomAttribute<ObsoleteAttribute>() != null
				|| (paramAttribute?.Deprecated ?? false);
		}

		private static bool ParamIsRequired(ParameterInfo param, SignalRParamAttribute paramAttribute)
		{
			return param.GetCustomAttribute<RequiredAttribute>() != null
				|| (paramAttribute?.Required ?? false);
		}

		private static Type GetParamType(ParameterInfo param, SignalRParamAttribute paramAttribute)
		{
			return paramAttribute?.ParamType ?? param.ParameterType;
		}

		private HubMethodsScan GetHubMethodsScan(SignalRHubAttribute hubAttribute)
		{
			var hubMethodsScan = hubAttribute.HubMethodsScan;
			if (hubMethodsScan == HubMethodsScan.Inherit) hubMethodsScan = _options.HubMethodsScan;
			return hubMethodsScan;
		}

		private XmlComments GetXmlComments(Type hub)
		{
			return _xmlComments.FirstOrDefault(x => x.Assembly?.Name?.Text == hub.Assembly.GetName().Name);
		}

		private static MemberElement GetHubXml(Type hub, XmlComments xmlComments)
		{
			return xmlComments?.Members?.FirstOrDefault(x => x.Name == hub.GetXmlCommentsName());
		}

		private static MemberElement GetMethodXml(MethodInfo method, XmlComments xmlComments)
		{
			return xmlComments?.Members?.FirstOrDefault(x => x.Name == method.GetXmlCommentsName());
		}

		private static bool TryGetReturnType(Type inType, out Type outType)
		{
			outType = inType;
			if (inType.IsGenericType)
			{
				if (inType.IsGenericTypeDefinition) return false;
				var genericTypeDef = inType.GetGenericTypeDefinition();
				if (genericTypeDef == typeof(Task<>)
					|| genericTypeDef == typeof(ValueTask<>))
				{
					outType = inType.GetGenericArguments()[0];
					return true;
				}
			}
			else
			{
				if (inType == typeof(void)
					|| inType == typeof(Task)
					|| inType == typeof(ValueTask)) return false;
			}
			return true;
		}

		private void LoadXmlComments()
		{
			var xmlSerializer = new XmlSerializer(typeof(XmlComments));
			foreach (var path in _options.PathsToXmlCommentsFiles)
			{
				using (var streamReader = new StreamReader(path))
				{
					var xmlComments = (XmlComments)xmlSerializer.Deserialize(streamReader);
					_xmlComments.Add(xmlComments);
				}
			}
		}

		private static ApiDescription GetMethodApiDescription(
			string tag,
			string methodPath,
			Operation operationType,
			string summary,
			string description)
		{
			return new ApiDescription
			{
				ActionDescriptor = new ActionDescriptor
				{
					DisplayName = string.Join(
						Constants.ApiDescriptionElementsSeparator.ToString(),
						tag, operationType.ToString().ToUpper(), methodPath, summary, description),
				},
				GroupName = tag,
				HttpMethod = operationType.ToString().ToUpper(),
				RelativePath = methodPath,
			};
		}

		private static ApiParameterDescription GetParameterApiDescription(
			string tag,
			string methodPath,
			Operation operationType,
			string methodSummary,
			string methodDescription,
			ParameterInfo param,
			Type paramType,
			string paramDescription)
		{
			return new ApiParameterDescription
			{
				Name = param.Name,
				Type = param.ParameterType,
				ParameterDescriptor = new ParameterDescriptor
				{
					Name = string.Join(
						Constants.ApiDescriptionElementsSeparator.ToString(),
						tag, operationType.ToString().ToUpper(), methodPath, methodSummary,
						methodDescription, param.Name, paramType.GetName(), paramDescription),
					ParameterType = paramType,
				},
			};
		}

		private void ApplyOperationFilters(
			OpenApiOperation operation,
			OpenApiDocument swaggerDoc,
			DocumentFilterContext context,
			MethodInfo method,
			ApiDescription apiDescription)
		{
			foreach (var filter in _options.OperationFilters)
			{
#if NET10_0 || NET11_0
				filter.Apply(
					operation,
					new OperationFilterContext(
						apiDescription,
						context.SchemaGenerator,
						context.SchemaRepository,
						swaggerDoc,
						method));
#else
				filter.Apply(
					operation,
					new OperationFilterContext(
						apiDescription,
						context.SchemaGenerator,
						context.SchemaRepository,
						method));
#endif
			}
		}

		private void ApplyParameterFilters(
			OpenApiParameter parameter,
			OpenApiDocument swaggerDoc,
			DocumentFilterContext context,
			ParameterInfo param,
			ApiParameterDescription apiParameterDescription)
		{
			foreach (var filter in _options.ParameterFilters)
			{
#if NET10_0 || NET11_0
				filter.Apply(
					parameter,
					new ParameterFilterContext(
						apiParameterDescription,
						context.SchemaGenerator,
						context.SchemaRepository,
						swaggerDoc,
						parameterInfo: param));
#else
				filter.Apply(
					parameter,
					new ParameterFilterContext(
						apiParameterDescription,
						context.SchemaGenerator,
						context.SchemaRepository,
						parameterInfo: param));
#endif
			}
		}

		private void ApplyRequestBodyFilters(
			OpenApiRequestBody requestBody,
			OpenApiDocument swaggerDoc,
			DocumentFilterContext context,
			ApiParameterDescription apiParameterDescription)
		{
			foreach (var filter in _options.RequestBodyFilters)
			{
#if NET10_0 || NET11_0
				filter.Apply(
					requestBody,
					new RequestBodyFilterContext(
						apiParameterDescription,
						null,
						context.SchemaGenerator,
						context.SchemaRepository,
						swaggerDoc));
#else
				filter.Apply(
					requestBody,
					new RequestBodyFilterContext(
						apiParameterDescription,
						null,
						context.SchemaGenerator,
						context.SchemaRepository));
#endif
			}
		}
	}
}
